using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Git;
using AwA.Code.Core.Languages;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable active session snapshot for the inline Git Gutter Peek Diff overlay anchored inside an <see cref="EditorPane"/>.
/// </summary>
internal sealed record GitGutterPeekSession(
    long SessionId,
    EditorTab SourceTab,
    string FilePath,
    string FileName,
    string? RepositoryRoot,
    string? RelativePath,
    string BaseText,
    string CurrentText,
    IReadOnlyList<GitDiffHunk> Hunks,
    int ActiveHunkIndex,
    int AnchorLineNumber,
    bool CanStage,
    bool IsWorking = false,
    string? ErrorMessage = null);

/// <summary>
/// Theme-reactive palette for the inline Git Gutter Peek Diff widget (Dark Modern, Light Modern, High Contrast).
/// </summary>
internal readonly record struct GitGutterPeekPalette(
    string SurfaceBg,
    string HeaderBg,
    string Border,
    string AccentBorder,
    string Text,
    string TextMuted,
    string LineNumberText,
    string RemovedBg,
    string RemovedGutterBg,
    string RemovedSign,
    string AddedBg,
    string AddedGutterBg,
    string AddedSign,
    string ErrorBg,
    string ErrorText,
    string Shadow)
{
    public static readonly GitGutterPeekPalette DarkModern = new(
        SurfaceBg: "#1e1e1e",
        HeaderBg: "#252526",
        Border: "#3c3c3c",
        AccentBorder: "#0078d4",
        Text: "#d4d4d4",
        TextMuted: "#9d9d9d",
        LineNumberText: "#858585",
        RemovedBg: "rgba(255, 0, 0, 0.14)",
        RemovedGutterBg: "rgba(241, 76, 76, 0.22)",
        RemovedSign: "#f14c4c",
        AddedBg: "rgba(46, 160, 67, 0.16)",
        AddedGutterBg: "rgba(46, 160, 67, 0.25)",
        AddedSign: "#3fb950",
        ErrorBg: "#3e1f1e",
        ErrorText: "#ffb8b3",
        Shadow: "0 6px 20px rgba(0, 0, 0, 0.48)");

    public static readonly GitGutterPeekPalette LightModern = new(
        SurfaceBg: "#ffffff",
        HeaderBg: "#f3f3f3",
        Border: "#d4d4d4",
        AccentBorder: "#005fb8",
        Text: "#1f1f1f",
        TextMuted: "#616161",
        LineNumberText: "#6e7681",
        RemovedBg: "rgba(255, 0, 0, 0.10)",
        RemovedGutterBg: "rgba(207, 34, 46, 0.14)",
        RemovedSign: "#cf222e",
        AddedBg: "rgba(46, 160, 67, 0.12)",
        AddedGutterBg: "rgba(26, 127, 55, 0.16)",
        AddedSign: "#1a7f37",
        ErrorBg: "#fdecec",
        ErrorText: "#a1260d",
        Shadow: "0 6px 18px rgba(0, 0, 0, 0.16)");

    public static readonly GitGutterPeekPalette HighContrast = new(
        SurfaceBg: "#000000",
        HeaderBg: "#000000",
        Border: "#6fc3df",
        AccentBorder: "#f38518",
        Text: "#ffffff",
        TextMuted: "#e5e5e5",
        LineNumberText: "#d4d4d4",
        RemovedBg: "rgba(244, 135, 113, 0.20)",
        RemovedGutterBg: "rgba(244, 135, 113, 0.32)",
        RemovedSign: "#ff6b6b",
        AddedBg: "rgba(35, 209, 139, 0.20)",
        AddedGutterBg: "rgba(35, 209, 139, 0.32)",
        AddedSign: "#23d18b",
        ErrorBg: "#000000",
        ErrorText: "#ff9e9e",
        Shadow: "none");

    public static GitGutterPeekPalette ForThemeKind(string themeKind) => themeKind switch
    {
        "light" => LightModern,
        "hc" => HighContrast,
        _ => DarkModern,
    };
}

/// <summary>
/// Inline VS Code-style Git Gutter Peek Diff overlay anchored inside <see cref="EditorPane"/>.
/// Supports hunk navigation (prev/next), one-click hunk staging, undoable in-buffer hunk revert, and Escape dismissal.
/// </summary>
internal sealed partial class GitGutterPeekView(Workbench owner, GitGutterPeekSession session) : Component
{
    private const double PeekMaxBodyHeightPx = 220.0;
    private const double EstimatedTotalHeightPx = 264.0;

    private readonly Ref<Element> rootRef = new();
    private Workbench owner = owner;
    private GitGutterPeekSession session = session;

    protected override bool CanAdoptProps(Component other) =>
        other is GitGutterPeekView next &&
        ReferenceEquals(owner, next.owner) &&
        session.SessionId == next.session.SessionId;

    protected override void AdoptProps(Component other)
    {
        var next = (GitGutterPeekView)other;
        owner = next.owner;
        session = next.session;
    }

    protected override void OnMount()
    {
        rootRef.Current?.Focus();
    }

    private void HandleKeyDownCapture(KeyEvent e)
    {
        switch (e.PhysicalKey)
        {
            case PhysicalKey.Escape:
                e.PreventDefault();
                e.StopPropagation();
                owner.CloseGitGutterPeekOnUi(restoreEditorFocus: true);
                break;

            case PhysicalKey.F3 when (e.Modifiers & KeyModifiers.Alt) != 0:
                e.PreventDefault();
                e.StopPropagation();
                owner.StepGitGutterPeekChangeOnUi((e.Modifiers & KeyModifiers.Shift) != 0 ? -1 : +1);
                break;
        }
    }

    private double ComputeTopOffsetPx(GitGutterPeekSession live)
    {
        var sourceEditor = live.SourceTab.View;
        var viewState = sourceEditor?.CaptureViewState();
        double fontSize = sourceEditor is not null && sourceEditor.FontSize > 0 ? sourceEditor.FontSize : 13.0;
        double lineHeight = sourceEditor is not null && sourceEditor.LineHeightPx > 0
            ? sourceEditor.LineHeightPx
            : Math.Max(19.0, fontSize * 1.45);

        int firstVisibleLine = viewState?.FirstVisiblePosition.LineNumber ?? 1;
        double deltaTop = viewState?.FirstVisibleLineDeltaTop ?? 0.0;
        int relativeLines = Math.Max(0, live.AnchorLineNumber - firstVisibleLine);
        double anchorBottomY = (relativeLines + 1) * lineHeight - deltaTop + 6.0;

        double paneHeight = 0;
        if (live.SourceTab.Group.Bounds.Current is { } groupEl)
        {
            var rect = groupEl.GetBoundingClientRect();
            if (rect.Height > 0)
                paneHeight = Math.Max(0, rect.Height - 57.0);
        }

        if (paneHeight > EstimatedTotalHeightPx + 24.0)
            return Math.Clamp(anchorBottomY, 16.0, paneHeight - EstimatedTotalHeightPx - 8.0);
        if (paneHeight > 0)
            return Math.Max(4.0, paneHeight - Math.Min(EstimatedTotalHeightPx, paneHeight - 8.0) - 4.0);

        return Math.Clamp(anchorBottomY, 16.0, 180.0);
    }

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        var live = owner.ActiveGitGutterPeekState.Value;
        if (live is null || live.SessionId != session.SessionId || live.Hunks.Count == 0)
            return new Fragment();

        session = live;
        int total = live.Hunks.Count;
        int activeIndex = Math.Clamp(live.ActiveHunkIndex, 0, total - 1);
        var hunk = live.Hunks[activeIndex];

        var themeKind = Workbench.ResolveTerminalThemeKind(owner.EffectiveColorThemeIdOnUi);
        var palette = GitGutterPeekPalette.ForThemeKind(themeKind);
        var monoFont = string.Join(", ", CodeFontPreferences.DefaultFontFamilies);
        double topPx = ComputeTopOffsetPx(live);

        var titleText = owner.L("gutterPeek.title", activeIndex + 1, total, live.FileName);
        var titleNode = new Text(titleText)
        {
            Class = "wb-truncate wb-git-gutter-peek-title",
            Style = $"font-size:12px;font-weight:600;color:{palette.Text};",
        };
        titleNode.Attributes["data-slot"] = "git-gutter-peek-title";

        var hunkRangeHint = FormatHunkRangeLabel(hunk);
        var rangeNode = new Text(hunkRangeHint)
        {
            Style = $"font-size:11px;color:{palette.TextMuted};flex-shrink:0;",
        };

        var prevBtn = BuildHeaderButton(
            label: owner.L("gutterPeek.previous"),
            slot: "git-gutter-peek-prev",
            icon: ArcIcons.ArrowUp,
            disabled: total <= 1 || live.IsWorking,
            textOnly: false,
            palette: palette,
            onClick: () => owner.StepGitGutterPeekChangeOnUi(-1));

        var nextBtn = BuildHeaderButton(
            label: owner.L("gutterPeek.next"),
            slot: "git-gutter-peek-next",
            icon: ArcIcons.ArrowDown,
            disabled: total <= 1 || live.IsWorking,
            textOnly: false,
            palette: palette,
            onClick: () => owner.StepGitGutterPeekChangeOnUi(+1));

        var stageBtn = BuildHeaderButton(
            label: owner.L("gutterPeek.stage"),
            slot: "git-gutter-peek-stage",
            icon: ArcIcons.Plus,
            disabled: !live.CanStage || live.IsWorking,
            textOnly: true,
            palette: palette,
            onClick: owner.TriggerStageActiveGitGutterPeekHunkFromUi);

        var revertBtn = BuildHeaderButton(
            label: owner.L("gutterPeek.revert"),
            slot: "git-gutter-peek-revert",
            icon: ArcIcons.RotateCcw,
            disabled: live.SourceTab.IsReadOnly || live.IsWorking,
            textOnly: true,
            palette: palette,
            onClick: () => owner.RevertActiveGitGutterPeekHunkOnUi());

        var closeBtn = BuildHeaderButton(
            label: owner.L("explorer.close"),
            slot: "git-gutter-peek-close",
            icon: ArcIcons.X,
            disabled: false,
            textOnly: false,
            palette: palette,
            onClick: () => owner.CloseGitGutterPeekOnUi(restoreEditorFocus: true));

        var header = new Div
        {
            Class = "wb-git-gutter-peek-header",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;height:28px;flex-shrink:0;padding:0 8px;background:{palette.HeaderBg};border-bottom:1px solid {palette.Border};color:{palette.Text};",
            Children =
            [
                Workbench.Glyph(ArcIcons.GitCompareArrows, 13),
                titleNode,
                rangeNode,
                new Div { Class = "wb-fill" },
                prevBtn,
                nextBtn,
                stageBtn,
                revertBtn,
                closeBtn,
            ],
        };
        header.Attributes["data-slot"] = "git-gutter-peek-header";

        var lineNodes = new NodeList(hunk.RemovedLines.Count + hunk.AddedLines.Count);
        for (int i = 0; i < hunk.RemovedLines.Count; i++)
        {
            int origLineNo = Math.Max(1, hunk.OriginalStartLine) + i;
            lineNodes.Add(BuildDiffLineRow(
                key: $"rem:{activeIndex}:{i}",
                lineNumber: origLineNo,
                sign: "-",
                content: hunk.RemovedLines[i],
                kind: "removed",
                rowBg: palette.RemovedBg,
                gutterBg: palette.RemovedGutterBg,
                signColor: palette.RemovedSign,
                lineNumberColor: palette.LineNumberText,
                textColor: palette.Text,
                monoFont: monoFont));
        }

        for (int i = 0; i < hunk.AddedLines.Count; i++)
        {
            int modLineNo = Math.Max(1, hunk.ModifiedStartLine) + i;
            lineNodes.Add(BuildDiffLineRow(
                key: $"add:{activeIndex}:{i}",
                lineNumber: modLineNo,
                sign: "+",
                content: hunk.AddedLines[i],
                kind: "added",
                rowBg: palette.AddedBg,
                gutterBg: palette.AddedGutterBg,
                signColor: palette.AddedSign,
                lineNumberColor: palette.LineNumberText,
                textColor: palette.Text,
                monoFont: monoFont));
        }

        var body = new Div
        {
            Class = "wb-git-gutter-peek-body",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:column;max-height:{PeekMaxBodyHeightPx:0.#}px;overflow-y:auto;overflow-x:auto;padding:4px 0;background:{palette.SurfaceBg};font-family:{monoFont};font-size:12px;line-height:19px;"),
            Children = lineNodes,
        };
        body.Attributes["data-slot"] = "git-gutter-peek-body";

        var containerChildren = new NodeList(3) { header };
        if (!string.IsNullOrWhiteSpace(live.ErrorMessage))
        {
            var errStrip = new Div
            {
                Style = $"padding:4px 10px;background:{palette.ErrorBg};color:{palette.ErrorText};font-size:11px;border-bottom:1px solid {palette.Border};flex-shrink:0;",
                Children = [new Text(live.ErrorMessage!)],
            };
            errStrip.Attributes["data-slot"] = "git-gutter-peek-error";
            containerChildren.Add(errStrip);
        }
        containerChildren.Add(body);

        var root = new Div
        {
            Ref = rootRef,
            TabIndex = 0,
            Class = "wb-git-gutter-peek",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:absolute;left:12px;right:18px;top:{topPx:0.#}px;z-index:42;display:flex;flex-direction:column;background:{palette.SurfaceBg};border:1px solid {palette.Border};border-top:2px solid {palette.AccentBorder};border-radius:4px;box-shadow:{palette.Shadow};overflow:hidden;outline:none;"),
            OnPointerDown = e => e.StopPropagation(),
            OnKeyDownCapture = HandleKeyDownCapture,
            Children = containerChildren,
        };
        root.Attributes["data-slot"] = "git-gutter-peek";
        root.Attributes["data-theme"] = themeKind;
        root.Attributes["data-hunk-index"] = activeIndex.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-hunk-count"] = total.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-line"] = live.AnchorLineNumber.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-can-stage"] = live.CanStage ? "true" : "false";
        return root;
    }

    private static Button BuildHeaderButton(
        string label,
        string slot,
        AwAUI.Svg.SvgDocument icon,
        bool disabled,
        bool textOnly,
        in GitGutterPeekPalette palette,
        Action onClick)
    {
        var btnChildren = textOnly
            ? new NodeList(2) { Workbench.Glyph(icon, 12), new Text(label) }
            : new NodeList(1) { Workbench.Glyph(icon, 13) };

        var btn = new Button
        {
            Class = textOnly ? "wb-button wb-git-gutter-peek-action" : "wb-button wb-tool",
            Disabled = disabled,
            Style = textOnly
                ? $"height:20px;padding:0 7px;border-radius:3px;font-size:11px;gap:4px;color:{palette.Text};border:1px solid {palette.Border};opacity:{(disabled ? "0.42" : "1")};cursor:{(disabled ? "default" : "pointer")};"
                : $"width:22px;height:22px;justify-content:center;border-radius:3px;color:{palette.Text};opacity:{(disabled ? "0.42" : "1")};cursor:{(disabled ? "default" : "pointer")};",
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onClick();
            },
            Children = btnChildren,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = slot;
        if (disabled)
            btn.Attributes["aria-disabled"] = "true";
        return btn;
    }

    private static Div BuildDiffLineRow(
        string key,
        int lineNumber,
        string sign,
        string content,
        string kind,
        string rowBg,
        string gutterBg,
        string signColor,
        string lineNumberColor,
        string textColor,
        string monoFont)
    {
        var lineNoText = new Text(lineNumber.ToString(CultureInfo.InvariantCulture))
        {
            Style = $"display:inline-block;width:44px;padding:0 8px 0 4px;text-align:right;color:{lineNumberColor};background:{gutterBg};flex-shrink:0;user-select:none;",
        };
        var signText = new Text(sign)
        {
            Style = $"display:inline-block;width:16px;text-align:center;font-weight:700;color:{signColor};flex-shrink:0;user-select:none;",
        };
        var codeText = new Text(content.Length > 0 ? content : " ")
        {
            Style = $"white-space:pre;color:{textColor};padding-right:12px;font-family:{monoFont};",
        };

        var row = new Div
        {
            Key = key,
            Class = $"wb-git-gutter-peek-line wb-git-gutter-peek-line-{kind}",
            Style = $"display:flex;flex-direction:row;align-items:baseline;min-height:19px;background:{rowBg};",
            Children = [lineNoText, signText, codeText],
        };
        row.Attributes["data-slot"] = "git-gutter-peek-line";
        row.Attributes["data-kind"] = kind;
        row.Attributes["data-line-number"] = lineNumber.ToString(CultureInfo.InvariantCulture);
        return row;
    }

    private static string FormatHunkRangeLabel(GitDiffHunk hunk)
    {
        if (hunk.RemovedLines.Count > 0 && hunk.AddedLines.Count > 0)
            return string.Create(CultureInfo.InvariantCulture, $"-{hunk.RemovedLines.Count} +{hunk.AddedLines.Count}");
        if (hunk.AddedLines.Count > 0)
            return string.Create(CultureInfo.InvariantCulture, $"+{hunk.AddedLines.Count}");
        return string.Create(CultureInfo.InvariantCulture, $"-{hunk.RemovedLines.Count}");
    }
}

public sealed partial class Workbench
{
    private readonly State<GitGutterPeekSession?> activeGitGutterPeek = new((GitGutterPeekSession?)null);
    private long nextGitGutterPeekSessionId;
    private long gitGutterPeekRequestSequence;

    internal State<GitGutterPeekSession?> ActiveGitGutterPeekState => activeGitGutterPeek;
    internal GitGutterPeekSession? ActiveGitGutterPeek => activeGitGutterPeek.Peek();
    public bool IsGitGutterPeekOpen => activeGitGutterPeek.Peek() is not null;
    public int GitGutterPeekHunkCount => activeGitGutterPeek.Peek()?.Hunks.Count ?? 0;
    public int GitGutterPeekActiveHunkIndex => activeGitGutterPeek.Peek()?.ActiveHunkIndex ?? -1;

    /// <summary>
    /// Opens the inline Git Gutter Peek Diff overlay for the currently active editor tab at <paramref name="lineNumber"/>
    /// (or the primary cursor line if omitted).
    /// </summary>
    public void OpenGitGutterPeekAtActiveEditorOnUi(int? lineNumber = null)
    {
        var activeTab = current.Peek();
        if (activeTab is null || activeTab.Session.IsDisposed)
            return;

        OpenGitGutterPeekOnUi(activeTab, lineNumber);
    }

    /// <summary>
    /// Awaitable entry point opening the inline Git Gutter Peek Diff overlay for the currently active editor tab.
    /// </summary>
    public Task<bool> OpenGitGutterPeekAtActiveEditorAsync(int? lineNumber = null, CancellationToken ct = default)
    {
        var activeTab = current.Peek();
        if (activeTab is null || activeTab.Session.IsDisposed)
            return Task.FromResult(false);

        return OpenGitGutterPeekAsync(activeTab, lineNumber, ct);
    }

    internal void OpenGitGutterPeekOnUi(EditorTab tab, int? lineNumber = null)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || tab.Session.IsDisposed)
            return;

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        TrackSourceControlUiOperation("scm.gutter_peek_open", ct => OpenGitGutterPeekAsync(tab, lineNumber, ct));
    }

    internal async Task<bool> OpenGitGutterPeekAsync(
        EditorTab tab,
        int? lineNumber = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || tab.Session.IsDisposed)
            return false;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var reqSeq = Interlocked.Increment(ref gitGutterPeekRequestSequence);

        string filePath;
        string currentText;
        string savedFallbackText;
        int requestedLine;

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
        {
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return false;
            filePath = tab.Document.Path;
            currentText = tab.Session.Buffer.GetText();
            savedFallbackText = tab.Document.Saved.Text;
            requestedLine = Math.Max(1, lineNumber ?? GetPrimaryCursorLineNumber(tab));
        }
        else
        {
            var captured = await InvokeOnUiAsync(() =>
            {
                if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                    return (Valid: false, Path: string.Empty, Current: string.Empty, Saved: string.Empty, Line: 1);
                return (
                    Valid: true,
                    Path: tab.Document.Path,
                    Current: tab.Session.Buffer.GetText(),
                    Saved: tab.Document.Saved.Text,
                    Line: Math.Max(1, lineNumber ?? GetPrimaryCursorLineNumber(tab)));
            }, ct).ConfigureAwait(false);

            if (!captured.Valid)
                return false;

            filePath = captured.Path;
            currentText = captured.Current;
            savedFallbackText = captured.Saved;
            requestedLine = captured.Line;
        }

        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        string baseText = savedFallbackText;
        string? repoRoot = null;
        string? relPath = null;
        bool canStage = false;

        if (CurrentGitEnabled)
        {
            try
            {
                var service = GetGitService();
                if (service.IsGitAvailable)
                {
                    repoRoot = await ResolveRepositoryRootForPathAsync(service, filePath, token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(repoRoot) &&
                        TryResolveRepoRelativePath(repoRoot, filePath, out var resolvedRel, out _, out _))
                    {
                        relPath = resolvedRel;
                        var indexBlob = await service.ReadIndexFileAsync(repoRoot, resolvedRel, token).ConfigureAwait(false);
                        if (!indexBlob.IsBinary)
                        {
                            baseText = indexBlob.Exists ? indexBlob.Text : string.Empty;
                            canStage = true;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                // Gracefully fall back to WorkingCopy.Saved.Text when index read is unavailable.
                baseText = savedFallbackText;
                repoRoot = null;
                relPath = null;
                canStage = false;
            }
        }

        var hunks = GitHunkPatchBuilder.ComputeHunks(baseText, currentText);
        if (hunks.Count == 0 && canStage && !string.Equals(savedFallbackText, currentText, StringComparison.Ordinal))
        {
            var savedHunks = GitHunkPatchBuilder.ComputeHunks(savedFallbackText, currentText);
            if (savedHunks.Count > 0)
            {
                baseText = savedFallbackText;
                hunks = savedHunks;
                canStage = false;
            }
        }

        if (hunks.Count == 0)
        {
            await InvokeOnUiSoftAsync(() =>
            {
                if (activeGitGutterPeek.Peek() is { } existing && ReferenceEquals(existing.SourceTab, tab))
                    activeGitGutterPeek.Value = null;
            }, ct).ConfigureAwait(false);
            return false;
        }

        int activeHunkIndex = SelectGitGutterPeekHunkIndex(hunks, requestedLine);
        int anchorLine = ResolveGitGutterPeekAnchorLine(hunks[activeHunkIndex], tab);
        var session = new GitGutterPeekSession(
            SessionId: Interlocked.Increment(ref nextGitGutterPeekSessionId),
            SourceTab: tab,
            FilePath: filePath,
            FileName: Path.GetFileName(filePath),
            RepositoryRoot: repoRoot,
            RelativePath: relPath,
            BaseText: baseText,
            CurrentText: currentText,
            Hunks: hunks,
            ActiveHunkIndex: activeHunkIndex,
            AnchorLineNumber: anchorLine,
            CanStage: canStage);

        bool committed = false;
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch) ||
                tab.Session.IsDisposed ||
                reqSeq < Volatile.Read(ref gitGutterPeekRequestSequence))
            {
                return;
            }

            if (activeGutterBreakpointEditor.Peek() is not null)
                activeGutterBreakpointEditor.Value = null;

            activeGitGutterPeek.Value = session;
            tab.View?.RevealLineInCenterIfOutsideViewport(Math.Clamp(anchorLine, 1, Math.Max(1, tab.Session.Buffer.LineCount)));
            committed = true;
        }, ct).ConfigureAwait(false);

        return committed;
    }

    /// <summary>
    /// Navigates to the previous (<paramref name="delta"/> &lt; 0) or next (<paramref name="delta"/> &gt; 0)
    /// change hunk inside the open inline Git Gutter Peek Diff overlay (wrapping cleanly).
    /// </summary>
    public void StepGitGutterPeekChangeOnUi(int delta)
    {
        if (delta == 0)
            return;

        if (!uiDispatcher.CheckAccess() && uiDispatcher.IsAlive)
        {
            RunSourceControlUiMutation(() => StepGitGutterPeekChangeOnUi(delta));
            return;
        }

        var session = activeGitGutterPeek.Peek();
        if (session is null || session.Hunks.Count == 0)
        {
            OpenGitGutterPeekAtActiveEditorOnUi();
            return;
        }

        int count = session.Hunks.Count;
        int nextIndex = ((session.ActiveHunkIndex + delta) % count + count) % count;
        int anchorLine = ResolveGitGutterPeekAnchorLine(session.Hunks[nextIndex], session.SourceTab);

        activeGitGutterPeek.Value = session with
        {
            ActiveHunkIndex = nextIndex,
            AnchorLineNumber = anchorLine,
            ErrorMessage = null,
        };

        if (!session.SourceTab.Session.IsDisposed)
        {
            int clamped = Math.Clamp(anchorLine, 1, Math.Max(1, session.SourceTab.Session.LineCountSafe()));
            session.SourceTab.View?.RevealLineInCenterIfOutsideViewport(clamped);
        }
    }

    /// <summary>
    /// Closes the inline Git Gutter Peek Diff overlay cleanly.
    /// </summary>
    public void CloseGitGutterPeekOnUi(bool restoreEditorFocus = false)
    {
        if (!uiDispatcher.CheckAccess() && uiDispatcher.IsAlive)
        {
            RunSourceControlUiMutation(() => CloseGitGutterPeekOnUi(restoreEditorFocus));
            return;
        }

        var previous = activeGitGutterPeek.Peek();
        if (previous is not null)
            activeGitGutterPeek.Value = null;

        if (restoreEditorFocus &&
            previous is not null &&
            !previous.SourceTab.Session.IsDisposed &&
            !IsTeardownStarted &&
            WindowScope.IsActive)
        {
            previous.SourceTab.View?.FocusEditor();
        }
    }

    /// <summary>
    /// Reverts the currently focused hunk in the inline Git Gutter Peek Diff directly onto the open
    /// <see cref="AwA.Arc.Editor.EditorDocument"/> via a single undoable <see cref="AwA.Arc.Editor.EditorDocumentEditBatch"/>.
    /// </summary>
    public bool RevertActiveGitGutterPeekHunkOnUi()
    {
        var session = activeGitGutterPeek.Peek();
        if (session is null || session.Hunks.Count == 0 || session.IsWorking)
            return false;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.IsReadOnly)
            return false;

        var currentText = tab.Session.Buffer.GetText();
        var liveHunks = string.Equals(currentText, session.CurrentText, StringComparison.Ordinal)
            ? session.Hunks
            : GitHunkPatchBuilder.ComputeHunks(session.BaseText, currentText);
        if (liveHunks.Count == 0)
        {
            CloseGitGutterPeekOnUi(restoreEditorFocus: true);
            return false;
        }

        int targetIndex = Math.Clamp(session.ActiveHunkIndex, 0, liveHunks.Count - 1);
        var targetHunk = liveHunks[targetIndex];
        var revertedText = GitHunkPatchBuilder.ApplyRevertHunkToText(currentText, targetHunk);

        if (!ApplyUndoableFullBufferEditOnUi(tab, revertedText, "git.gutterPeek.revert"))
            return false;

        var remainingHunks = GitHunkPatchBuilder.ComputeHunks(session.BaseText, revertedText);
        if (remainingHunks.Count == 0)
        {
            CloseGitGutterPeekOnUi(restoreEditorFocus: true);
        }
        else
        {
            int nextIndex = Math.Clamp(targetIndex, 0, remainingHunks.Count - 1);
            int nextAnchor = ResolveGitGutterPeekAnchorLine(remainingHunks[nextIndex], tab);
            activeGitGutterPeek.Value = session with
            {
                CurrentText = revertedText,
                Hunks = remainingHunks,
                ActiveHunkIndex = nextIndex,
                AnchorLineNumber = nextAnchor,
                ErrorMessage = null,
            };
        }

        RefreshEditorGitGutterTrackedOnUi(tab);
        return true;
    }

    internal void TriggerStageActiveGitGutterPeekHunkFromUi()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        TrackSourceControlUiOperation("scm.gutter_peek_stage", ct => StageActiveGitGutterPeekHunkAsync(ct));
    }

    /// <summary>
    /// Stages the currently focused hunk in the inline Git Gutter Peek Diff into the Git index via
    /// <see cref="IGitRepositoryService.StageHunkAsync"/> and refreshes Git status, editor gutter indicators, and peek state.
    /// </summary>
    public async Task<GitScmOperationResult> StageActiveGitGutterPeekHunkAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var session = activeGitGutterPeek.Peek();
        if (session is null || session.Hunks.Count == 0)
            return new GitScmOperationResult(false, L("gutterPeek.noSession"), gitStatus.Peek());

        if (!session.CanStage ||
            string.IsNullOrWhiteSpace(session.RepositoryRoot) ||
            string.IsNullOrWhiteSpace(session.RelativePath))
        {
            return new GitScmOperationResult(false, L("gutterPeek.cannotStage"), gitStatus.Peek());
        }

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return new GitScmOperationResult(false, L("gutterPeek.sourceClosed"), gitStatus.Peek());

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        int targetIndex = Math.Clamp(session.ActiveHunkIndex, 0, session.Hunks.Count - 1);
        var targetHunk = session.Hunks[targetIndex];
        var repoRoot = session.RepositoryRoot;
        var relPath = session.RelativePath;

        await InvokeOnUiSoftAsync(() =>
        {
            if (activeGitGutterPeek.Peek()?.SessionId == session.SessionId)
                activeGitGutterPeek.Value = session with { IsWorking = true, ErrorMessage = null };
        }, ct).ConfigureAwait(false);

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        try
        {
            var result = await service.StageHunkAsync(repoRoot, relPath, targetHunk, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            ClearGitBlameCache();
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("gutterPeek.stageFailed");
                await InvokeOnUiSoftAsync(() =>
                {
                    if (activeGitGutterPeek.Peek()?.SessionId == session.SessionId)
                        activeGitGutterPeek.Value = session with { IsWorking = false, ErrorMessage = err };
                }, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            var refreshedIndex = await service.ReadIndexFileAsync(repoRoot, relPath, token).ConfigureAwait(false);
            var nextBaseText = refreshedIndex.Exists && !refreshedIndex.IsBinary ? refreshedIndex.Text : string.Empty;

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;

                RefreshAllOpenEditorsGitGutterAndBlameOnUi(invalidateBlameCache: true);

                if (activeGitGutterPeek.Peek()?.SessionId != session.SessionId)
                    return;

                if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                {
                    activeGitGutterPeek.Value = null;
                    return;
                }

                var liveCurrent = tab.Session.Buffer.GetText();
                var remainingHunks = GitHunkPatchBuilder.ComputeHunks(nextBaseText, liveCurrent);
                if (remainingHunks.Count == 0)
                {
                    activeGitGutterPeek.Value = null;
                    tab.View?.FocusEditor();
                }
                else
                {
                    int nextIndex = Math.Clamp(targetIndex, 0, remainingHunks.Count - 1);
                    int nextAnchor = ResolveGitGutterPeekAnchorLine(remainingHunks[nextIndex], tab);
                    activeGitGutterPeek.Value = session with
                    {
                        BaseText = nextBaseText,
                        CurrentText = liveCurrent,
                        Hunks = remainingHunks,
                        ActiveHunkIndex = nextIndex,
                        AnchorLineNumber = nextAnchor,
                        IsWorking = false,
                        ErrorMessage = null,
                    };
                }
            }, ct).ConfigureAwait(false);

            return new GitScmOperationResult(true, L("gutterPeek.staged"), updated);
        }
        catch (OperationCanceledException)
        {
            await InvokeOnUiSoftAsync(() =>
            {
                if (activeGitGutterPeek.Peek()?.SessionId == session.SessionId)
                    activeGitGutterPeek.Value = session with { IsWorking = false };
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal void OnEditorPaneUnmountedForGitGutterPeekOnUi(EditorTab tab)
    {
        if (activeGitGutterPeek.Peek() is { } session && ReferenceEquals(session.SourceTab, tab))
            activeGitGutterPeek.Value = null;
    }

    internal static int SelectGitGutterPeekHunkIndex(IReadOnlyList<GitDiffHunk> hunks, int lineNumber)
    {
        if (hunks.Count <= 1)
            return 0;

        int targetLine = Math.Max(1, lineNumber);
        for (int i = 0; i < hunks.Count; i++)
        {
            var h = hunks[i];
            if (h.ModifiedLineCount > 0)
            {
                int start = Math.Max(1, h.ModifiedStartLine);
                int end = start + h.ModifiedLineCount - 1;
                if (targetLine >= start && targetLine <= end)
                    return i;
            }
            else
            {
                int anchor = Math.Max(1, h.ModifiedStartLine);
                if (targetLine == anchor)
                    return i;
            }
        }

        int bestIdx = 0;
        int bestDist = int.MaxValue;
        for (int i = 0; i < hunks.Count; i++)
        {
            var h = hunks[i];
            int anchor = Math.Max(1, h.ModifiedStartLine);
            int end = h.ModifiedLineCount > 0 ? anchor + h.ModifiedLineCount - 1 : anchor;
            int dist = targetLine < anchor
                ? anchor - targetLine
                : targetLine > end
                    ? targetLine - end
                    : 0;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static int ResolveGitGutterPeekAnchorLine(GitDiffHunk hunk, EditorTab tab)
    {
        int raw = hunk.ModifiedLineCount > 0
            ? Math.Max(1, hunk.ModifiedStartLine)
            : Math.Max(1, hunk.ModifiedStartLine);
        int maxLines = Math.Max(1, tab.Session.LineCountSafe());
        return Math.Clamp(raw, 1, maxLines);
    }
}

internal static class EditorSessionLineCountExtensions
{
    internal static int LineCountSafe(this EditorSession session) =>
        session.IsDisposed || session.Buffer.IsDisposed ? 1 : Math.Max(1, session.Buffer.LineCount);
}
