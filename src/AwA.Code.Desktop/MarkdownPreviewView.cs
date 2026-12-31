using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Code.Core.Markdown;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal readonly record struct MarkdownAlertPalette(
    string Accent,
    string Background,
    string Border,
    string Title);

/// <summary>
/// Self-contained theme palette for <see cref="MarkdownPreviewView"/> supporting
/// VS Code Dark Modern, Light Modern, and High Contrast with zero external CSS dependency.
/// </summary>
internal readonly record struct MarkdownPreviewPalette(
    string SurfaceBg,
    string HeaderBg,
    string Border,
    string SubtleBorder,
    string HeadingBorder,
    string Text,
    string HeadingText,
    string MutedText,
    string LinkText,
    string InlineCodeBg,
    string InlineCodeBorder,
    string InlineCodeText,
    string CodeBlockBg,
    string CodeBlockHeaderBg,
    string CodeBlockBorder,
    string CodeBlockText,
    string QuoteBorder,
    string QuoteBg,
    string QuoteText,
    string TableHeaderBg,
    string TableAltRowBg,
    string TableBorder,
    string ButtonBg,
    string ButtonBorder,
    string ButtonText,
    string LivePillBg,
    string LivePillBorder,
    string LiveDotColor,
    string TaskCheckedColor,
    string TaskUncheckedColor,
    string ImagePillBg,
    string ImagePillBorder,
    string ActiveAnchorBg,
    MarkdownAlertPalette NoteAlert,
    MarkdownAlertPalette TipAlert,
    MarkdownAlertPalette ImportantAlert,
    MarkdownAlertPalette WarningAlert,
    MarkdownAlertPalette CautionAlert)
{
    public static readonly MarkdownPreviewPalette DarkModern = new(
        SurfaceBg: "#1f1f1f",
        HeaderBg: "#181818",
        Border: "#2b2b2b",
        SubtleBorder: "#383838",
        HeadingBorder: "#333333",
        Text: "#cccccc",
        HeadingText: "#e6e6e6",
        MutedText: "#9d9d9d",
        LinkText: "#3794ff",
        InlineCodeBg: "#2d2d30",
        InlineCodeBorder: "#3e3e42",
        InlineCodeText: "#ce9178",
        CodeBlockBg: "#181818",
        CodeBlockHeaderBg: "#252526",
        CodeBlockBorder: "#333333",
        CodeBlockText: "#d4d4d4",
        QuoteBorder: "#4e5d6c",
        QuoteBg: "#252526",
        QuoteText: "#b4b4b4",
        TableHeaderBg: "#252526",
        TableAltRowBg: "#232325",
        TableBorder: "#383838",
        ButtonBg: "#2d2d30",
        ButtonBorder: "#3e3e42",
        ButtonText: "#e0e0e0",
        LivePillBg: "#1c2b24",
        LivePillBorder: "#2c4c3c",
        LiveDotColor: "#4ec9b0",
        TaskCheckedColor: "#89d185",
        TaskUncheckedColor: "#8c8c8c",
        ImagePillBg: "#252526",
        ImagePillBorder: "#3e3e42",
        ActiveAnchorBg: "#264f78",
        NoteAlert: new("#3794ff", "#162436", "#264f78", "#58a6ff"),
        TipAlert: new("#3fb950", "#15291c", "#265336", "#56d364"),
        ImportantAlert: new("#a371f7", "#251c36", "#4a3470", "#bc8cff"),
        WarningAlert: new("#d29922", "#2e2514", "#5e4819", "#e3b341"),
        CautionAlert: new("#f85149", "#331819", "#6b282b", "#ff7b72"));

    public static readonly MarkdownPreviewPalette LightModern = new(
        SurfaceBg: "#ffffff",
        HeaderBg: "#f8f8f8",
        Border: "#e5e5e5",
        SubtleBorder: "#d8dee4",
        HeadingBorder: "#e5e5e5",
        Text: "#24292f",
        HeadingText: "#1f2328",
        MutedText: "#57606a",
        LinkText: "#0969da",
        InlineCodeBg: "#eff1f3",
        InlineCodeBorder: "#d0d7de",
        InlineCodeText: "#9a3412",
        CodeBlockBg: "#f6f8fa",
        CodeBlockHeaderBg: "#eef1f4",
        CodeBlockBorder: "#d0d7de",
        CodeBlockText: "#1f2328",
        QuoteBorder: "#d0d7de",
        QuoteBg: "#f6f8fa",
        QuoteText: "#57606a",
        TableHeaderBg: "#f6f8fa",
        TableAltRowBg: "#f9fafb",
        TableBorder: "#d0d7de",
        ButtonBg: "#ffffff",
        ButtonBorder: "#d0d7de",
        ButtonText: "#24292f",
        LivePillBg: "#dafbe1",
        LivePillBorder: "#82e596",
        LiveDotColor: "#1a7f37",
        TaskCheckedColor: "#1a7f37",
        TaskUncheckedColor: "#6e7781",
        ImagePillBg: "#f6f8fa",
        ImagePillBorder: "#d0d7de",
        ActiveAnchorBg: "#ddf4ff",
        NoteAlert: new("#0969da", "#ddf4ff", "#54aeff", "#0969da"),
        TipAlert: new("#1a7f37", "#dafbe1", "#4ac26b", "#1a7f37"),
        ImportantAlert: new("#8250df", "#fbefff", "#c297ff", "#8250df"),
        WarningAlert: new("#9a6700", "#fff8c5", "#d4a72c", "#9a6700"),
        CautionAlert: new("#cf222e", "#ffebe9", "#ff8182", "#cf222e"));

    public static readonly MarkdownPreviewPalette HighContrast = new(
        SurfaceBg: "#000000",
        HeaderBg: "#000000",
        Border: "#6fc3df",
        SubtleBorder: "#6fc3df",
        HeadingBorder: "#6fc3df",
        Text: "#ffffff",
        HeadingText: "#ffffff",
        MutedText: "#e5e5e5",
        LinkText: "#75beff",
        InlineCodeBg: "#000000",
        InlineCodeBorder: "#6fc3df",
        InlineCodeText: "#ffd27f",
        CodeBlockBg: "#000000",
        CodeBlockHeaderBg: "#0a0a0a",
        CodeBlockBorder: "#6fc3df",
        CodeBlockText: "#ffffff",
        QuoteBorder: "#6fc3df",
        QuoteBg: "#000000",
        QuoteText: "#f0f0f0",
        TableHeaderBg: "#0a0a0a",
        TableAltRowBg: "#080808",
        TableBorder: "#6fc3df",
        ButtonBg: "#000000",
        ButtonBorder: "#6fc3df",
        ButtonText: "#ffffff",
        LivePillBg: "#000000",
        LivePillBorder: "#89d185",
        LiveDotColor: "#89d185",
        TaskCheckedColor: "#89d185",
        TaskUncheckedColor: "#ffffff",
        ImagePillBg: "#000000",
        ImagePillBorder: "#6fc3df",
        ActiveAnchorBg: "#264f78",
        NoteAlert: new("#75beff", "#000000", "#75beff", "#75beff"),
        TipAlert: new("#89d185", "#000000", "#89d185", "#89d185"),
        ImportantAlert: new("#d2a8ff", "#000000", "#d2a8ff", "#d2a8ff"),
        WarningAlert: new("#ffd27f", "#000000", "#ffd27f", "#ffd27f"),
        CautionAlert: new("#ff7b72", "#000000", "#ff7b72", "#ff7b72"));

    public static MarkdownPreviewPalette ForThemeKind(string themeKind) => themeKind switch
    {
        "light" => LightModern,
        "hc" => HighContrast,
        _ => DarkModern,
    };

    public MarkdownAlertPalette ForAlertKind(string alertKind) => alertKind switch
    {
        "TIP" => TipAlert,
        "IMPORTANT" => ImportantAlert,
        "WARNING" => WarningAlert,
        "CAUTION" => CautionAlert,
        _ => NoteAlert,
    };
}

/// <summary>
/// Self-contained VS Code Official GitHub-style Live Markdown Preview AwAUI component.
/// Subscribes to <see cref="Workbench.MarkdownPreviewState"/>,
/// <see cref="Workbench.MarkdownPreviewContentRevisionState"/>, and
/// <see cref="Workbench.AppearanceRevisionState"/> so live edits and Dark/Light/High Contrast
/// theme changes re-render instantaneously with zero external CSS dependency.
/// </summary>
internal sealed partial class MarkdownPreviewView(Workbench owner) : Component
{
    private const string MonoFontStack = "Menlo, Consolas, 'SF Mono', 'JetBrains Mono', monospace";

    private readonly record struct InlineRenderContext(
        MarkdownPreviewPalette Palette,
        double FontSizePx,
        double LineHeightPx,
        string BaseColor,
        int BaseFontWeight,
        bool Bold,
        bool Italic,
        bool Strikethrough,
        bool InsideLink);

    private Workbench owner = owner;
    private readonly ScrollController previewScrollController = new();
    private readonly Ref<Element> previewBodyRef = new();
    private readonly Ref<Element> previewContentRef = new();
    private readonly Ref<Element> inlineEditorRef = new();
    private bool applyingProgrammaticPreviewScroll;
    private double lastProgrammaticPreviewScrollY = double.NaN;
    private long cachedSessionRevision = -1;
    private long cachedContentRevision = -1;
    private string? cachedSourceText;
    private MarkdownDocumentAst cachedAst = MarkdownDocumentAst.Empty;

    protected override bool CanAdoptProps(Component other) =>
        other is MarkdownPreviewView next && ReferenceEquals(owner, next.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((MarkdownPreviewView)other).owner;

    protected override Node Build()
    {
        var session = owner.MarkdownPreviewState.Value;
        var contentRevision = owner.MarkdownPreviewContentRevisionState.Value;
        _ = owner.AppearanceRevisionState.Value;
        var copiedCodeKey = owner.MarkdownPreviewCopiedCodeKeyState.Value;
        var activeAnchorSlug = owner.MarkdownPreviewActiveAnchorSlugState.Value;
        var scrollSyncTarget = owner.MarkdownPreviewScrollSyncTargetState.Value;
        var activeInlineEdit = owner.MarkdownInlineEditState.Value;

        UseEffect(() =>
        {
            if (session is null || scrollSyncTarget is not { } target)
                return null;

            ApplyEditorScrollSyncToPreview(target.SourceTopLine);
            return null;
        }, session?.Revision, scrollSyncTarget?.Revision, contentRevision);

        UseEffect(() =>
        {
            if (session is not { IsLiveEditor: true } || activeInlineEdit is null)
                return null;

            bool cancelled = false;
            inlineEditorRef.Current?.Focus();
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    inlineEditorRef.Current?.Focus();
            });
            return () => cancelled = true;
        }, session?.Revision, session?.IsLiveEditor, activeInlineEdit?.SessionId);

        if (session is null)
            return new Fragment();

        var themeKind = ResolveThemeKind(owner.EffectiveColorThemeIdOnUi);
        var palette = MarkdownPreviewPalette.ForThemeKind(themeKind);

        var sourceText = owner.GetMarkdownPreviewSourceTextOnUi();
        var ast = GetOrParseAst(session.Revision, contentRevision, sourceText);

        var body = BuildBody(
            ast,
            palette,
            copiedCodeKey,
            activeAnchorSlug,
            session.IsSplitSide,
            session.IsLiveEditor,
            session.IsLiveEditor ? activeInlineEdit : null);

        var root = new Div
        {
            Style = $"display:flex;flex-direction:column;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;background-color:{palette.SurfaceBg};color:{palette.Text};{(session.IsSplitSide ? $"border-left:1px solid {palette.Border};" : string.Empty)}",
            Children = session.IsSplitSide ? [BuildHeader(session, ast, activeAnchorSlug, palette), body] : [body],
        };
        root.Attributes["data-slot"] = "markdown-preview";
        root.Attributes["data-markdown-theme"] = themeKind;
        root.Attributes["data-file-path"] = session.FilePath;
        root.Attributes["data-split-side"] = session.IsSplitSide ? "true" : "false";
        root.Attributes["data-live-editor"] = session.IsLiveEditor ? "true" : "false";
        return root;
    }

    private MarkdownDocumentAst GetOrParseAst(long sessionRevision, long contentRevision, string sourceText)
    {
        if (cachedSessionRevision == sessionRevision &&
            cachedContentRevision == contentRevision &&
            string.Equals(cachedSourceText, sourceText, StringComparison.Ordinal))
        {
            return cachedAst;
        }

        cachedSessionRevision = sessionRevision;
        cachedContentRevision = contentRevision;
        cachedSourceText = sourceText;
        cachedAst = MarkdownBlockParser.Parse(sourceText);
        return cachedAst;
    }

    private Node BuildHeader(
        MarkdownPreviewSession session,
        MarkdownDocumentAst ast,
        string? activeAnchorSlug,
        MarkdownPreviewPalette palette)
    {
        _ = activeAnchorSlug;
        var bookIcon = new Svg(session.IsLiveEditor ? ArcIcons.Pencil : ArcIcons.BookOpen)
        {
            Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{palette.LinkText};",
        };

        var titleText = new Text(owner.L(session.IsLiveEditor ? "markdown.editorTitle" : "markdown.previewTitle", session.Title))
        {
            Style = $"font-size:12.5px;font-weight:600;line-height:18px;color:{palette.HeadingText};min-width:0;overflow:hidden;white-space:nowrap;text-overflow:ellipsis;",
        };

        var liveDot = new Div
        {
            Style = $"width:6px;height:6px;border-radius:3px;flex-shrink:0;background-color:{palette.LiveDotColor};",
        };
        var liveIndicator = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:5px;padding:1px 7px;border-radius:10px;flex-shrink:0;background-color:{palette.LivePillBg};border:1px solid {palette.LivePillBorder};",
            Children =
            [
                liveDot,
                new Text(owner.L(session.IsLiveEditor ? "markdown.liveEditorBadge" : "markdown.liveSync"))
                {
                    Style = $"font-size:11px;line-height:16px;color:{palette.LiveDotColor};white-space:nowrap;",
                },
            ],
        };
        liveIndicator.Attributes["data-slot"] = "markdown-preview-live-indicator";

        var leftGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;flex:1;overflow:hidden;",
            Children = [bookIcon, titleText, liveIndicator],
        };

        var capturedSession = session;
        var capturedAst = ast;
        var modeToggleBtn = BuildToolbarButton(
            slot: "markdown-editor-mode-toggle",
            label: owner.L(session.IsLiveEditor ? "markdown.modePreview" : "markdown.modeEdit"),
            icon: session.IsLiveEditor ? ArcIcons.BookOpen : ArcIcons.Pencil,
            palette: palette,
            onClick: () => owner.SetMarkdownPreviewLiveEditorModeOnUi(!capturedSession.IsLiveEditor));

        var syncBtn = BuildToolbarButton(
            slot: "markdown-preview-sync-source",
            label: owner.L("markdown.goToSource"),
            icon: ArcIcons.Code,
            palette: palette,
            onClick: () =>
            {
                int liveSyncLine = ResolveHeaderSyncLine(
                    capturedSession,
                    capturedAst,
                    owner.MarkdownPreviewActiveAnchorSlugState.Peek());
                owner.SyncMarkdownPreviewSourceLineOnUi(liveSyncLine, MarkdownSourceReveal.GoToSource);
            });

        var closeBtn = BuildToolbarButton(
            slot: "markdown-preview-close",
            label: owner.L("markdown.closePreview"),
            icon: ArcIcons.X,
            palette: palette,
            onClick: owner.CloseMarkdownPreviewOnUi);

        var rightGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;",
            Children = [modeToggleBtn, syncBtn, closeBtn],
        };

        var header = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;height:36px;padding:0 12px;flex-shrink:0;background-color:{palette.HeaderBg};border-bottom:1px solid {palette.Border};",
            Children = [leftGroup, rightGroup],
        };
        header.Attributes["data-slot"] = "markdown-preview-header";
        return header;
    }

    private static int ResolveHeaderSyncLine(
        MarkdownPreviewSession session,
        MarkdownDocumentAst ast,
        string? activeAnchorSlug)
    {
        if (!string.IsNullOrEmpty(activeAnchorSlug))
        {
            for (int i = 0; i < ast.Headings.Count; i++)
            {
                if (string.Equals(ast.Headings[i].Slug, activeAnchorSlug, StringComparison.OrdinalIgnoreCase))
                    return ast.Headings[i].SourceStartLine;
            }
        }

        if (session.SourceTab.Selections.Count > 0)
            return Math.Max(1, session.SourceTab.Selections[0].PositionLineNumber);

        return ast.Blocks.Count > 0 ? ast.Blocks[0].SourceStartLine : 1;
    }

    private Node BuildBody(
        MarkdownDocumentAst ast,
        MarkdownPreviewPalette palette,
        string? copiedCodeKey,
        string? activeAnchorSlug,
        bool isSplitSide,
        bool isLiveEditor,
        MarkdownInlineEditSession? activeInlineEdit)
    {
        var blockNodes = new NodeList();
        if (ast.Blocks.Count == 0)
        {
            if (isLiveEditor && activeInlineEdit is not null)
            {
                blockNodes.Add(BuildInlineSourceEditor(activeInlineEdit, palette, inlineListItem: false));
            }
            else if (isLiveEditor)
            {
                var emptyEditable = new Div
                {
                    Style = $"padding:14px 16px;border-radius:6px;border:1px dashed {palette.SubtleBorder};cursor:text;color:{palette.MutedText};",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        owner.BeginMarkdownInlineEditOnUi(1, 1);
                    },
                    Children =
                    [
                        new Text(owner.L("markdown.emptyEditable"))
                        {
                            Style = $"font-size:13px;line-height:20px;color:{palette.MutedText};",
                        },
                    ],
                };
                emptyEditable.Attributes["data-slot"] = "markdown-preview-empty";
                blockNodes.Add(emptyEditable);
            }
            else
            {
                var emptyHint = new Text(owner.L("markdown.empty"))
                {
                    Style = $"font-size:13px;line-height:20px;color:{palette.MutedText};",
                };
                emptyHint.Attributes["data-slot"] = "markdown-preview-empty";
                blockNodes.Add(emptyHint);
            }
        }
        else
        {
            bool renderedInlineEditor = false;
            for (int i = 0; i < ast.Blocks.Count; i++)
            {
                var block = ast.Blocks[i];
                if (isLiveEditor && activeInlineEdit is not null)
                {
                    if (block is MarkdownListBlock list &&
                        activeInlineEdit.StartLine == activeInlineEdit.EndLine &&
                        list.SourceStartLine <= activeInlineEdit.StartLine &&
                        activeInlineEdit.EndLine <= list.SourceEndLine &&
                        ListContainsExactItemLine(list, activeInlineEdit.StartLine))
                    {
                        blockNodes.Add(BuildListBlock(list, palette, listDepth: 0, isLiveEditor: true, activeInlineEdit: activeInlineEdit));
                        renderedInlineEditor = true;
                        continue;
                    }

                    bool overlaps = block.SourceStartLine <= activeInlineEdit.EndLine &&
                                    block.SourceEndLine >= activeInlineEdit.StartLine;
                    if (overlaps)
                    {
                        if (!renderedInlineEditor)
                        {
                            blockNodes.Add(BuildInlineSourceEditor(activeInlineEdit, palette, inlineListItem: false));
                            renderedInlineEditor = true;
                        }
                        continue;
                    }

                    if (!renderedInlineEditor && block.SourceStartLine > activeInlineEdit.EndLine)
                    {
                        blockNodes.Add(BuildInlineSourceEditor(activeInlineEdit, palette, inlineListItem: false));
                        renderedInlineEditor = true;
                    }
                }

                blockNodes.Add(BuildBlockNode(
                    block,
                    palette,
                    copiedCodeKey,
                    activeAnchorSlug,
                    blockIndex: i,
                    listDepth: 0,
                    isLiveEditor: isLiveEditor,
                    activeInlineEdit: null));
            }

            if (isLiveEditor && activeInlineEdit is not null && !renderedInlineEditor)
            {
                blockNodes.Add(BuildInlineSourceEditor(activeInlineEdit, palette, inlineListItem: false));
            }
        }

        if (isLiveEditor)
        {
            var appendZone = new Div
            {
                Style = $"min-height:48px;padding:10px 4px;cursor:text;color:{palette.MutedText};opacity:0.65;display:flex;align-items:flex-start;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (owner.MarkdownInlineEditState.Peek() is not null)
                        owner.CommitMarkdownInlineEditOnUi();
                    else
                        owner.AppendAndEditMarkdownBlockOnUi();
                },
                Children =
                [
                    new Text(owner.L("markdown.appendBlock"))
                    {
                        Style = $"font-size:12px;line-height:18px;color:{palette.MutedText};",
                    },
                ],
            };
            appendZone.Attributes["data-slot"] = "markdown-editor-append-block";
            blockNodes.Add(appendZone);
        }

        var content = new Div
        {
            Ref = previewContentRef,
            Style = "display:flex;flex-direction:column;gap:12px;min-width:0;width:100%;flex-shrink:0;",
            Children = blockNodes,
        };

        var body = new Div
        {
            Ref = previewBodyRef,
            ScrollController = previewScrollController,
            OnScroll = HandlePreviewScroll,
            OnClick = isLiveEditor
                ? _ =>
                {
                    if (owner.MarkdownInlineEditState.Peek() is not null)
                        owner.CommitMarkdownInlineEditOnUi();
                }
                : null,
            Style = $"flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;padding:{(isSplitSide ? "20px 24px 28px" : "20px 5% 28px")};display:flex;flex-direction:column;background-color:{palette.SurfaceBg};color:{palette.Text};",
            TabIndex = 0,
            Children = [content],
        };
        body.Attributes["data-slot"] = "markdown-preview-body";
        return body;
    }

    private static bool ListContainsExactItemLine(MarkdownListBlock list, int lineNumber)
    {
        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            if (item.SourceLine == lineNumber)
                return true;
            for (int c = 0; c < item.Children.Count; c++)
            {
                if (ListContainsExactItemLine(item.Children[c], lineNumber))
                    return true;
            }
        }
        return false;
    }

    private const double DefaultInlineEditorAvailableWidthPx = 520.0;
    private const double InlineEditorApproxMonoCharWidthPx = 8.0;
    private const int InlineEditorLineHeightPx = 20;
    private const int InlineEditorVerticalPaddingAndSlackPx = 24;
    private const int InlineEditorMinHeightPx = 44;
    private const int InlineEditorMaxHeightPx = 640;

    internal static int EstimateInlineEditorVisualLineCount(string? text, double availableWidthPx)
    {
        if (string.IsNullOrEmpty(text))
            return 1;

        double effectiveWidth = double.IsFinite(availableWidthPx) && availableWidthPx > 0
            ? availableWidthPx
            : DefaultInlineEditorAvailableWidthPx;
        int columnsPerLine = Math.Max(16, (int)Math.Floor(effectiveWidth / InlineEditorApproxMonoCharWidthPx));

        int totalVisualLines = 0;
        int currentLineColumns = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\r')
            {
                totalVisualLines += currentLineColumns == 0
                    ? 1
                    : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;
                currentLineColumns = 0;
                i += (i + 1 < text.Length && text[i + 1] == '\n') ? 2 : 1;
                continue;
            }
            if (c == '\n')
            {
                totalVisualLines += currentLineColumns == 0
                    ? 1
                    : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;
                currentLineColumns = 0;
                i++;
                continue;
            }
            if (c == '\t')
            {
                currentLineColumns += 4 - (currentLineColumns % 4);
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int charsConsumed) == System.Buffers.OperationStatus.Done &&
                charsConsumed > 0)
            {
                currentLineColumns += IsWideDisplayRune(rune) ? 2 : 1;
                i += charsConsumed;
            }
            else
            {
                currentLineColumns += 1;
                i++;
            }
        }

        totalVisualLines += currentLineColumns == 0
            ? 1
            : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;

        return Math.Max(1, totalVisualLines);
    }

    internal static int ComputeInlineEditorHeightPx(string? text, double availableWidthPx)
    {
        int visualLines = EstimateInlineEditorVisualLineCount(text, availableWidthPx);
        return Math.Clamp(
            visualLines * InlineEditorLineHeightPx + InlineEditorVerticalPaddingAndSlackPx,
            InlineEditorMinHeightPx,
            InlineEditorMaxHeightPx);
    }

    private static bool IsWideDisplayRune(Rune rune)
    {
        int cp = rune.Value;
        return cp >= 0x1100 && (
            cp <= 0x115F ||
            cp is 0x2329 or 0x232A ||
            (cp >= 0x2E80 && cp <= 0x303E) ||
            (cp >= 0x3040 && cp <= 0xA4CF) ||
            (cp >= 0xAC00 && cp <= 0xD7A3) ||
            (cp >= 0xF900 && cp <= 0xFAFF) ||
            (cp >= 0xFE10 && cp <= 0xFE19) ||
            (cp >= 0xFE30 && cp <= 0xFE6F) ||
            (cp >= 0xFF00 && cp <= 0xFF60) ||
            (cp >= 0xFFE0 && cp <= 0xFFE6) ||
            (cp >= 0x1F300 && cp <= 0x1FAFF) ||
            (cp >= 0x20000 && cp <= 0x3FFFD));
    }

    private double ResolveInlineEditorAvailableWidthPx(bool inlineListItem)
    {
        double containerWidth = 0;
        if (previewContentRef.Current is { IsAttached: true } contentEl)
        {
            var rect = contentEl.GetBoundingClientRect();
            if (rect.IsFinite && rect.Width > 0f)
                containerWidth = rect.Width;
        }
        if (containerWidth <= 0 && previewBodyRef.Current is { IsAttached: true } bodyEl)
        {
            var rect = bodyEl.GetBoundingClientRect();
            if (rect.IsFinite && rect.Width > 0f)
                containerWidth = Math.Max(0, rect.Width - 48.0);
        }

        if (containerWidth <= 0)
            return DefaultInlineEditorAvailableWidthPx;

        double deduction = inlineListItem ? 64.0 : 32.0;
        return Math.Max(180.0, containerWidth - deduction);
    }

    private Node BuildInlineSourceEditor(
        MarkdownInlineEditSession edit,
        MarkdownPreviewPalette palette,
        bool inlineListItem)
    {
        double availableWidthPx = ResolveInlineEditorAvailableWidthPx(inlineListItem);
        int visualLineCount = EstimateInlineEditorVisualLineCount(edit.DraftText, availableWidthPx);
        int inputHeightPx = Math.Clamp(
            visualLineCount * InlineEditorLineHeightPx + InlineEditorVerticalPaddingAndSlackPx,
            InlineEditorMinHeightPx,
            InlineEditorMaxHeightPx);
        string lineBadge = edit.StartLine == edit.EndLine
            ? string.Create(CultureInfo.InvariantCulture, $"L{edit.StartLine}")
            : string.Create(CultureInfo.InvariantCulture, $"L{edit.StartLine}–L{edit.EndLine}");

        var doneBtn = new Button
        {
            Style = $"height:20px;padding:0 8px;border-radius:4px;cursor:pointer;background-color:{palette.ButtonBg};border:1px solid {palette.ButtonBorder};color:{palette.ButtonText};font-size:11px;line-height:16px;flex-shrink:0;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.CommitMarkdownInlineEditOnUi();
            },
            Children =
            [
                new Text(owner.L("markdown.inlineEditDone"))
                {
                    Style = $"font-size:11px;line-height:16px;color:{palette.ButtonText};white-space:nowrap;",
                },
            ],
        };
        doneBtn.Attributes["type"] = "button";
        doneBtn.Attributes["data-slot"] = "md-inline-editor-done";

        var metaBar = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;flex-shrink:0;padding:4px 8px;border-top-left-radius:5px;border-top-right-radius:5px;background-color:{palette.CodeBlockHeaderBg};border-bottom:1px solid {palette.CodeBlockBorder};",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;",
                    Children =
                    [
                        new Text(lineBadge)
                        {
                            Style = $"font-family:{MonoFontStack};font-size:11px;font-weight:600;line-height:16px;color:{palette.LinkText};",
                        },
                        new Text(owner.L("markdown.inlineEditHint"))
                        {
                            Style = $"font-size:11px;line-height:16px;color:{palette.MutedText};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                        },
                    ],
                },
                doneBtn,
            ],
        };

        var input = new TextArea
        {
            Ref = inlineEditorRef,
            Value = edit.DraftText,
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"width:100%;height:{inputHeightPx}px;min-height:{inputHeightPx}px;max-height:{InlineEditorMaxHeightPx}px;box-sizing:border-box;flex-shrink:0;overflow-y:auto;overflow-x:hidden;white-space:pre-wrap;word-break:break-word;padding:8px 10px;border:none;border-bottom-left-radius:5px;border-bottom-right-radius:5px;outline:none;background-color:{palette.CodeBlockBg};color:{palette.CodeBlockText};font-family:{MonoFontStack};font-size:13px;line-height:{InlineEditorLineHeightPx}px;"),
            OnInput = e => owner.UpdateMarkdownInlineEditDraftOnUi(e.Value),
            OnKeyDown = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape ||
                    ((e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.NumpadEnter) &&
                     (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CommitMarkdownInlineEditOnUi();
                }
            },
        };
        input.Attributes["data-slot"] = "md-inline-editor-input";
        input.Attributes["data-visual-lines"] = visualLineCount.ToString(CultureInfo.InvariantCulture);
        input.Attributes["data-editor-height-px"] = inputHeightPx.ToString(CultureInfo.InvariantCulture);
        input.Attributes["aria-label"] = owner.L("markdown.clickToEditBlock", edit.StartLine);

        var wrapper = new Div
        {
            Key = $"md-inline-editor:{edit.SessionId}",
            Style = $"display:flex;flex-direction:column;flex-shrink:0;min-width:0;width:100%;border-radius:6px;overflow:visible;border:1px solid {palette.LinkText};background-color:{palette.CodeBlockBg};{(inlineListItem ? "margin:2px 0;" : string.Empty)}",
            OnClick = e => e.StopPropagation(),
            Children = [metaBar, input],
        };
        wrapper.Attributes["data-slot"] = "md-inline-editor";
        wrapper.Attributes["data-source-line"] = edit.StartLine.ToString(CultureInfo.InvariantCulture);
        wrapper.Attributes["data-source-end-line"] = edit.EndLine.ToString(CultureInfo.InvariantCulture);
        wrapper.Attributes["data-inline-list-item"] = inlineListItem ? "true" : "false";
        return wrapper;
    }

    private void ApplyEditorScrollSyncToPreview(double sourceTopLine)
    {
        if (previewBodyRef.Current is not { IsAttached: true })
            return;

        double viewportH = previewScrollController.ViewportSize.Height;
        double contentH = previewScrollController.ContentSize.Height;
        if (viewportH <= 0.0 || contentH <= 0.0)
        {
            var bodyRect = previewBodyRef.Current.GetBoundingClientRect();
            var contentRect = previewContentRef.Current?.GetBoundingClientRect() ?? default;
            if (viewportH <= 0.0 && bodyRect.IsFinite && bodyRect.Height > 0f)
                viewportH = bodyRect.Height;
            if (contentH <= 0.0 && contentRect.IsFinite && contentRect.Height > 0f)
                contentH = contentRect.Height;
        }

        if (contentH <= viewportH)
            return;

        var anchors = CollectRenderedBlockAnchors();
        int totalLines = owner.GetMarkdownPreviewSourceLineCountOnUi();
        double targetY = MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(
            sourceTopLine,
            totalLines,
            anchors,
            contentH,
            viewportH);

        if (Math.Abs(previewScrollController.OffsetY - targetY) < 0.75)
            return;

        applyingProgrammaticPreviewScroll = true;
        lastProgrammaticPreviewScrollY = targetY;
        owner.MarkProgrammaticMarkdownPreviewScrollOnUi();
        try
        {
            previewScrollController.JumpTo(previewScrollController.OffsetX, targetY);
        }
        finally
        {
            applyingProgrammaticPreviewScroll = false;
        }
    }

    private void HandlePreviewScroll(ScrollEvent e)
    {
        if (applyingProgrammaticPreviewScroll)
            return;

        if (owner.IsMarkdownPreviewToEditorScrollSyncSuppressedOnUi())
        {
            if (double.IsNaN(lastProgrammaticPreviewScrollY) ||
                Math.Abs(e.Offset.Y - lastProgrammaticPreviewScrollY) <= 2.0)
            {
                return;
            }
        }

        lastProgrammaticPreviewScrollY = double.NaN;

        double viewportH = previewScrollController.ViewportSize.Height;
        double contentH = previewScrollController.ContentSize.Height;
        if (viewportH <= 0.0 && previewBodyRef.Current is { IsAttached: true } bodyEl)
        {
            var rect = bodyEl.GetBoundingClientRect();
            if (rect.IsFinite && rect.Height > 0f)
                viewportH = rect.Height;
        }
        if (contentH <= 0.0 && previewContentRef.Current is { IsAttached: true } contentEl)
        {
            var rect = contentEl.GetBoundingClientRect();
            if (rect.IsFinite && rect.Height > 0f)
                contentH = rect.Height;
        }

        var anchors = CollectRenderedBlockAnchors();
        int totalLines = owner.GetMarkdownPreviewSourceLineCountOnUi();
        double sourceLine = MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(
            Math.Max(0.0, e.Offset.Y),
            totalLines,
            anchors,
            contentH,
            viewportH);

        owner.SyncSourceEditorScrollFromMarkdownPreviewOnUi(sourceLine);
    }

    private MarkdownScrollAnchor[] CollectRenderedBlockAnchors()
    {
        if (previewContentRef.Current is not { IsAttached: true } contentEl || contentEl.Children.Count == 0)
            return [];

        var contentRect = contentEl.GetBoundingClientRect();
        if (!contentRect.IsFinite)
            return [];

        var list = new List<MarkdownScrollAnchor>(contentEl.Children.Count);
        foreach (var child in contentEl.Children)
        {
            var startAttr = child.GetAttribute("data-source-line");
            if (string.IsNullOrEmpty(startAttr) ||
                !int.TryParse(startAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int startLine) ||
                startLine < 1)
            {
                continue;
            }

            int endLine = startLine;
            var endAttr = child.GetAttribute("data-source-end-line");
            if (!string.IsNullOrEmpty(endAttr) &&
                int.TryParse(endAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedEnd) &&
                parsedEnd >= startLine)
            {
                endLine = parsedEnd;
            }

            var rect = child.GetBoundingClientRect();
            if (!rect.IsFinite)
                continue;

            double topPx = Math.Max(0.0, rect.Top - contentRect.Top);
            double bottomPx = Math.Max(topPx, rect.Bottom - contentRect.Top);
            list.Add(new MarkdownScrollAnchor(startLine, endLine, topPx, bottomPx));
        }

        return list.Count == 0 ? [] : [.. list];
    }

    private Node BuildBlockNode(
        MarkdownBlock block,
        MarkdownPreviewPalette palette,
        string? copiedCodeKey,
        string? activeAnchorSlug,
        int blockIndex,
        int listDepth,
        bool isLiveEditor = false,
        MarkdownInlineEditSession? activeInlineEdit = null) => block switch
    {
        MarkdownHeadingBlock h => BuildHeadingBlock(h, palette, activeAnchorSlug, isLiveEditor),
        MarkdownParagraphBlock p => BuildParagraphBlock(p, palette, isLiveEditor),
        MarkdownCodeBlock c => BuildCodeBlock(c, palette, copiedCodeKey, blockIndex, isLiveEditor),
        MarkdownQuoteBlock q => BuildQuoteOrAlertBlock(q, palette, copiedCodeKey, activeAnchorSlug, blockIndex, isLiveEditor),
        MarkdownListBlock l => BuildListBlock(l, palette, listDepth, isLiveEditor, activeInlineEdit),
        MarkdownTableBlock t => BuildTableBlock(t, palette, isLiveEditor),
        MarkdownHorizontalRuleBlock hr => BuildHorizontalRuleBlock(hr, palette, isLiveEditor),
    };

    private Node BuildHeadingBlock(
        MarkdownHeadingBlock heading,
        MarkdownPreviewPalette palette,
        string? activeAnchorSlug,
        bool isLiveEditor)
    {
        var (fontSize, lineHeight, topMargin) = heading.Level switch
        {
            1 => (26.0, 34.0, 4.0),
            2 => (21.0, 29.0, 10.0),
            3 => (17.0, 24.0, 8.0),
            4 => (15.0, 22.0, 6.0),
            5 => (14.0, 20.0, 4.0),
            _ => (13.0, 19.0, 4.0),
        };

        bool hasBottomBorder = heading.Level is 1 or 2;
        bool isActiveAnchor = !string.IsNullOrEmpty(activeAnchorSlug) &&
                              string.Equals(activeAnchorSlug, heading.Slug, StringComparison.OrdinalIgnoreCase);

        string color = heading.Level == 6 ? palette.MutedText : palette.HeadingText;
        var ctx = new InlineRenderContext(
            Palette: palette,
            FontSizePx: fontSize,
            LineHeightPx: lineHeight,
            BaseColor: color,
            BaseFontWeight: 600,
            Bold: false,
            Italic: false,
            Strikethrough: false,
            InsideLink: false);

        var borderCss = hasBottomBorder
            ? $"border-bottom:1px solid {palette.HeadingBorder};padding-bottom:6px;"
            : string.Empty;
        var activeBgCss = isActiveAnchor
            ? $"background-color:{palette.ActiveAnchorBg};border-radius:4px;padding:3px 6px;"
            : string.Empty;

        int capturedStart = heading.SourceStartLine;
        int capturedEnd = heading.SourceEndLine;
        var node = new Div
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;flex-shrink:0;gap:0;min-width:0;max-width:100%;margin-top:{topMargin:0.#}px;cursor:{(isLiveEditor ? "text" : "pointer")};{borderCss}{activeBgCss}"),
            OnClick = e =>
            {
                if (isLiveEditor)
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedStart, capturedEnd);
                }
                else
                {
                    owner.SyncMarkdownPreviewSourceLineOnUi(capturedStart, MarkdownSourceReveal.ShowSource);
                }
            },
            Children = BuildInlineNodes(heading.Inlines, ctx),
        };
        node.Attributes["data-slot"] = "md-heading";
        node.Attributes["data-level"] = heading.Level.ToString(CultureInfo.InvariantCulture);
        node.Attributes["data-slug"] = heading.Slug;
        node.Attributes["data-source-line"] = heading.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        node.Attributes["data-source-end-line"] = heading.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        node.Attributes["title"] = owner.L(isLiveEditor ? "markdown.clickToEditBlock" : "markdown.goToHeading", heading.SourceStartLine);
        return node;
    }

    private Node BuildParagraphBlock(MarkdownParagraphBlock paragraph, MarkdownPreviewPalette palette, bool isLiveEditor)
    {
        var ctx = new InlineRenderContext(
            Palette: palette,
            FontSizePx: 14.0,
            LineHeightPx: 22.0,
            BaseColor: palette.Text,
            BaseFontWeight: 400,
            Bold: false,
            Italic: false,
            Strikethrough: false,
            InsideLink: false);

        int capturedStart = paragraph.SourceStartLine;
        int capturedEnd = paragraph.SourceEndLine;
        var node = new Div
        {
            Style = $"display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;flex-shrink:0;gap:0;min-width:0;max-width:100%;overflow-wrap:anywhere;word-break:break-word;{(isLiveEditor ? "cursor:text;" : string.Empty)}",
            OnClick = isLiveEditor
                ? e =>
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedStart, capturedEnd);
                }
                : null,
            Children = BuildInlineNodes(paragraph.Inlines, ctx),
        };
        node.Attributes["data-slot"] = "md-paragraph";
        node.Attributes["data-source-line"] = paragraph.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        node.Attributes["data-source-end-line"] = paragraph.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        if (isLiveEditor)
            node.Attributes["title"] = owner.L("markdown.clickToEditBlock", paragraph.SourceStartLine);
        return node;
    }

    private Node BuildCodeBlock(
        MarkdownCodeBlock code,
        MarkdownPreviewPalette palette,
        string? copiedCodeKey,
        int blockIndex,
        bool isLiveEditor)
    {
        var langLabel = string.IsNullOrWhiteSpace(code.Language) ? "plaintext" : code.Language;
        var blockKey = string.Create(CultureInfo.InvariantCulture, $"code:{code.SourceStartLine}:{blockIndex}");
        bool isCopied = string.Equals(copiedCodeKey, blockKey, StringComparison.Ordinal);

        var capturedCode = code.Code;
        var capturedKey = blockKey;
        var copyIcon = new Svg(isCopied ? ArcIcons.Check : ArcIcons.Copy)
        {
            Style = $"width:12px;height:12px;flex-shrink:0;pointer-events:none;color:{(isCopied ? palette.LiveDotColor : palette.ButtonText)};",
        };
        var copyBtn = new Button
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:4px;height:22px;padding:0 8px;border-radius:4px;cursor:pointer;background-color:{palette.ButtonBg};border:1px solid {palette.ButtonBorder};color:{(isCopied ? palette.LiveDotColor : palette.ButtonText)};font-size:11px;line-height:16px;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.CopyMarkdownCodeBlockOnUi(capturedCode, capturedKey);
            },
            Children = [copyIcon, new Text(isCopied ? owner.L("markdown.copied") : owner.L("markdown.copy")) { Style = $"font-size:11px;line-height:16px;color:{(isCopied ? palette.LiveDotColor : palette.ButtonText)};" }],
        };
        copyBtn.Attributes["type"] = "button";
        copyBtn.Attributes["title"] = owner.L("markdown.copyCodeBlock");
        copyBtn.Attributes["aria-label"] = owner.L("markdown.copyCodeBlock");
        copyBtn.Attributes["data-slot"] = "md-code-copy";
        copyBtn.Attributes["data-copied"] = isCopied ? "true" : "false";

        var headerBar = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:5px 10px;flex-shrink:0;background-color:{palette.CodeBlockHeaderBg};border-bottom:1px solid {palette.CodeBlockBorder};",
            Children =
            [
                new Text(langLabel)
                {
                    Style = $"font-family:{MonoFontStack};font-size:11px;font-weight:600;line-height:16px;color:{palette.MutedText};",
                },
                copyBtn,
            ],
        };

        var codeBody = new Div
        {
            Style = $"padding:10px 12px;min-width:0;max-width:100%;flex-shrink:0;overflow-x:auto;background-color:{palette.CodeBlockBg};",
            Children =
            [
                new Text(code.Code)
                {
                    Style = $"font-family:{MonoFontStack};font-size:12.5px;line-height:19px;color:{palette.CodeBlockText};white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;min-width:0;max-width:100%;",
                },
            ],
        };

        int capturedCodeStart = code.SourceStartLine;
        int capturedCodeEnd = code.SourceEndLine;
        var container = new Div
        {
            Style = $"display:flex;flex-direction:column;flex-shrink:0;min-width:0;max-width:100%;border-radius:6px;overflow:hidden;border:1px solid {palette.CodeBlockBorder};background-color:{palette.CodeBlockBg};{(isLiveEditor ? "cursor:text;" : string.Empty)}",
            OnClick = isLiveEditor
                ? e =>
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedCodeStart, capturedCodeEnd);
                }
                : null,
            Children = [headerBar, codeBody],
        };
        container.Attributes["data-slot"] = "md-code-block";
        container.Attributes["data-language"] = code.Language;
        container.Attributes["data-source-line"] = code.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        container.Attributes["data-source-end-line"] = code.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        return container;
    }

    private Node BuildQuoteOrAlertBlock(
        MarkdownQuoteBlock quote,
        MarkdownPreviewPalette palette,
        string? copiedCodeKey,
        string? activeAnchorSlug,
        int blockIndex,
        bool isLiveEditor)
    {
        var innerChildren = new NodeList();
        int capturedQuoteStart = quote.SourceStartLine;
        int capturedQuoteEnd = quote.SourceEndLine;

        if (quote.AlertKind is { Length: > 0 } alertKind)
        {
            var alertPalette = palette.ForAlertKind(alertKind);
            var alertIcon = alertKind switch
            {
                "TIP" => ArcIcons.Lightbulb,
                "IMPORTANT" => ArcIcons.CircleAlert,
                "WARNING" => ArcIcons.TriangleAlert,
                "CAUTION" => ArcIcons.Ban,
                _ => ArcIcons.Info,
            };

            var titleRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;",
                Children =
                [
                    new Svg(alertIcon)
                    {
                        Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{alertPalette.Title};",
                    },
                    new Text(alertKind)
                    {
                        Style = $"font-size:12.5px;font-weight:700;line-height:18px;color:{alertPalette.Title};",
                    },
                ],
            };
            innerChildren.Add(titleRow);

            for (int i = 0; i < quote.Children.Count; i++)
                innerChildren.Add(BuildBlockNode(quote.Children[i], palette, copiedCodeKey, activeAnchorSlug, blockIndex * 31 + i, listDepth: 0));

            var alertBox = new Div
            {
                Style = $"display:flex;flex-direction:column;flex-shrink:0;gap:8px;min-width:0;max-width:100%;padding:10px 14px;border-radius:6px;border:1px solid {alertPalette.Border};border-left:4px solid {alertPalette.Accent};background-color:{alertPalette.Background};{(isLiveEditor ? "cursor:text;" : string.Empty)}",
                OnClick = isLiveEditor
                    ? e =>
                    {
                        e.StopPropagation();
                        owner.BeginMarkdownInlineEditOnUi(capturedQuoteStart, capturedQuoteEnd);
                    }
                    : null,
                Children = innerChildren,
            };
            alertBox.Attributes["data-slot"] = "md-alert";
            alertBox.Attributes["data-alert-kind"] = alertKind;
            alertBox.Attributes["data-source-line"] = quote.SourceStartLine.ToString(CultureInfo.InvariantCulture);
            alertBox.Attributes["data-source-end-line"] = quote.SourceEndLine.ToString(CultureInfo.InvariantCulture);
            return alertBox;
        }

        for (int i = 0; i < quote.Children.Count; i++)
            innerChildren.Add(BuildBlockNode(quote.Children[i], palette, copiedCodeKey, activeAnchorSlug, blockIndex * 31 + i, listDepth: 0));

        var quoteBox = new Div
        {
            Style = $"display:flex;flex-direction:column;flex-shrink:0;gap:8px;min-width:0;max-width:100%;padding:8px 14px;border-left:3px solid {palette.QuoteBorder};background-color:{palette.QuoteBg};border-radius:0 4px 4px 0;color:{palette.QuoteText};{(isLiveEditor ? "cursor:text;" : string.Empty)}",
            OnClick = isLiveEditor
                ? e =>
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedQuoteStart, capturedQuoteEnd);
                }
                : null,
            Children = innerChildren,
        };
        quoteBox.Attributes["data-slot"] = "md-blockquote";
        quoteBox.Attributes["data-source-line"] = quote.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        quoteBox.Attributes["data-source-end-line"] = quote.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        return quoteBox;
    }

    private Node BuildListBlock(
        MarkdownListBlock list,
        MarkdownPreviewPalette palette,
        int listDepth,
        bool isLiveEditor = false,
        MarkdownInlineEditSession? activeInlineEdit = null)
    {
        var itemNodes = new NodeList();
        var inlineCtx = new InlineRenderContext(
            Palette: palette,
            FontSizePx: 14.0,
            LineHeightPx: 22.0,
            BaseColor: palette.Text,
            BaseFontWeight: 400,
            Bold: false,
            Italic: false,
            Strikethrough: false,
            InsideLink: false);

        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            if (isLiveEditor &&
                activeInlineEdit is not null &&
                activeInlineEdit.StartLine == item.SourceLine &&
                activeInlineEdit.EndLine == item.SourceLine)
            {
                itemNodes.Add(BuildInlineSourceEditor(activeInlineEdit, palette, inlineListItem: true));
                continue;
            }

            int capturedItemLine = item.SourceLine;
            var contentChildren = new NodeList
            {
                new Div
                {
                    Style = $"display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;gap:0;min-width:0;max-width:100%;{(isLiveEditor ? "cursor:text;" : string.Empty)}",
                    OnClick = isLiveEditor
                        ? e =>
                        {
                            e.StopPropagation();
                            owner.BeginMarkdownInlineEditOnUi(capturedItemLine, capturedItemLine);
                        }
                        : null,
                    Children = BuildInlineNodes(item.Inlines, inlineCtx),
                },
            };

            for (int c = 0; c < item.Children.Count; c++)
                contentChildren.Add(BuildListBlock(item.Children[c], palette, listDepth + 1, isLiveEditor, activeInlineEdit));

            var bodyCol = new Div
            {
                Style = "display:flex;flex-direction:column;gap:4px;flex:1;min-width:0;max-width:100%;",
                Children = contentChildren,
            };

            Node markerNode;
            string slotName;
            if (item.TaskChecked is { } isChecked)
            {
                slotName = "md-task-item";
                if (isLiveEditor)
                {
                    var checkBtn = new Button
                    {
                        Style = $"padding:0;margin:0;border:none;background-color:transparent;cursor:pointer;font-size:14px;line-height:22px;flex-shrink:0;width:18px;text-align:center;font-weight:600;color:{(isChecked ? palette.TaskCheckedColor : palette.TaskUncheckedColor)};",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            owner.ToggleMarkdownTaskCheckboxOnUi(capturedItemLine);
                        },
                        Children =
                        [
                            new Text(isChecked ? "☑" : "☐")
                            {
                                Style = $"font-size:14px;line-height:22px;font-weight:600;color:{(isChecked ? palette.TaskCheckedColor : palette.TaskUncheckedColor)};",
                            },
                        ],
                    };
                    checkBtn.Attributes["type"] = "button";
                    checkBtn.Attributes["data-slot"] = "md-task-checkbox";
                    checkBtn.Attributes["data-source-line"] = capturedItemLine.ToString(CultureInfo.InvariantCulture);
                    markerNode = checkBtn;
                }
                else
                {
                    markerNode = new Text(isChecked ? "☑" : "☐")
                    {
                        Style = $"font-size:14px;line-height:22px;flex-shrink:0;width:18px;text-align:center;font-weight:600;color:{(isChecked ? palette.TaskCheckedColor : palette.TaskUncheckedColor)};",
                    };
                }
            }
            else
            {
                slotName = "md-list-item";
                string markerText = list.Ordered
                    ? string.Create(CultureInfo.InvariantCulture, $"{list.StartNumber + i}.")
                    : listDepth switch
                    {
                        0 => "•",
                        1 => "◦",
                        _ => "▪",
                    };
                markerNode = new Text(markerText)
                {
                    Style = $"font-size:13.5px;line-height:22px;flex-shrink:0;min-width:{(list.Ordered ? "22px" : "14px")};color:{palette.MutedText};",
                };
            }

            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:6px;min-width:0;max-width:100%;",
                Children = [markerNode, bodyCol],
            };
            row.Attributes["data-slot"] = slotName;
            row.Attributes["data-source-line"] = item.SourceLine.ToString(CultureInfo.InvariantCulture);
            if (item.TaskChecked is { } checkedVal)
                row.Attributes["data-checked"] = checkedVal ? "true" : "false";

            itemNodes.Add(row);
        }

        var indentCss = listDepth > 0 ? "padding-left:18px;margin-top:2px;" : "padding-left:4px;";
        var listContainer = new Div
        {
            Style = $"display:flex;flex-direction:column;flex-shrink:0;gap:5px;min-width:0;max-width:100%;{indentCss}",
            Children = itemNodes,
        };
        listContainer.Attributes["data-slot"] = "md-list";
        listContainer.Attributes["data-ordered"] = list.Ordered ? "true" : "false";
        listContainer.Attributes["data-source-line"] = list.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        listContainer.Attributes["data-source-end-line"] = list.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        return listContainer;
    }

    private Node BuildTableBlock(MarkdownTableBlock table, MarkdownPreviewPalette palette, bool isLiveEditor)
    {
        var rowNodes = new NodeList();
        int colCount = Math.Max(table.Headers.Count, table.Alignments.Count);

        var headerCtx = new InlineRenderContext(
            Palette: palette,
            FontSizePx: 13.0,
            LineHeightPx: 20.0,
            BaseColor: palette.HeadingText,
            BaseFontWeight: 600,
            Bold: false,
            Italic: false,
            Strikethrough: false,
            InsideLink: false);

        var headerCells = new NodeList();
        for (int c = 0; c < colCount; c++)
        {
            var align = c < table.Alignments.Count ? table.Alignments[c] : MarkdownTableColumnAlignment.None;
            var cellInlines = c < table.Headers.Count ? table.Headers[c] : [];
            headerCells.Add(BuildTableCell(cellInlines, align, isLastCol: c == colCount - 1, isHeader: true, headerCtx, palette));
        }

        var headerRow = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:stretch;flex-shrink:0;min-width:0;width:100%;background-color:{palette.TableHeaderBg};{(table.Rows.Count > 0 ? $"border-bottom:1px solid {palette.TableBorder};" : string.Empty)}",
            Children = headerCells,
        };
        headerRow.Attributes["data-slot"] = "md-table-header-row";
        rowNodes.Add(headerRow);

        var cellCtx = new InlineRenderContext(
            Palette: palette,
            FontSizePx: 13.0,
            LineHeightPx: 20.0,
            BaseColor: palette.Text,
            BaseFontWeight: 400,
            Bold: false,
            Italic: false,
            Strikethrough: false,
            InsideLink: false);

        for (int r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            var cells = new NodeList();
            for (int c = 0; c < colCount; c++)
            {
                var align = c < table.Alignments.Count ? table.Alignments[c] : MarkdownTableColumnAlignment.None;
                var cellInlines = c < row.Count ? row[c] : [];
                cells.Add(BuildTableCell(cellInlines, align, isLastCol: c == colCount - 1, isHeader: false, cellCtx, palette));
            }

            string rowBg = (r & 1) == 1 ? palette.TableAltRowBg : palette.SurfaceBg;
            string rowBorder = r < table.Rows.Count - 1 ? $"border-bottom:1px solid {palette.TableBorder};" : string.Empty;
            var bodyRow = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:stretch;flex-shrink:0;min-width:0;width:100%;background-color:{rowBg};{rowBorder}",
                Children = cells,
            };
            bodyRow.Attributes["data-slot"] = "md-table-row";
            rowNodes.Add(bodyRow);
        }

        int capturedTableStart = table.SourceStartLine;
        int capturedTableEnd = table.SourceEndLine;
        var tableBox = new Div
        {
            Style = $"display:flex;flex-direction:column;flex-shrink:0;min-width:0;width:100%;border:1px solid {palette.TableBorder};border-radius:6px;overflow:hidden;background-color:{palette.SurfaceBg};{(isLiveEditor ? "cursor:text;" : string.Empty)}",
            OnClick = isLiveEditor
                ? e =>
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedTableStart, capturedTableEnd);
                }
                : null,
            Children = rowNodes,
        };
        tableBox.Attributes["data-slot"] = "md-table";
        tableBox.Attributes["data-source-line"] = table.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        tableBox.Attributes["data-source-end-line"] = table.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        return tableBox;
    }

    private Node BuildTableCell(
        IReadOnlyList<MarkdownInline> inlines,
        MarkdownTableColumnAlignment alignment,
        bool isLastCol,
        bool isHeader,
        InlineRenderContext ctx,
        MarkdownPreviewPalette palette)
    {
        var (justify, textAlign, alignAttr) = alignment switch
        {
            MarkdownTableColumnAlignment.Center => ("center", "center", "center"),
            MarkdownTableColumnAlignment.Right => ("flex-end", "right", "right"),
            MarkdownTableColumnAlignment.Left => ("flex-start", "left", "left"),
            _ => ("flex-start", "left", "none"),
        };

        string rightBorder = isLastCol ? string.Empty : $"border-right:1px solid {palette.TableBorder};";
        var cell = new Div
        {
            Style = $"flex:1;min-width:64px;padding:7px 10px;display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;justify-content:{justify};text-align:{textAlign};gap:0;overflow-wrap:anywhere;word-break:break-word;{rightBorder}",
            Children = BuildInlineNodes(inlines, ctx),
        };
        cell.Attributes["data-slot"] = isHeader ? "md-table-header-cell" : "md-table-cell";
        cell.Attributes["data-align"] = alignAttr;
        return cell;
    }

    private Node BuildHorizontalRuleBlock(MarkdownHorizontalRuleBlock hr, MarkdownPreviewPalette palette, bool isLiveEditor)
    {
        int capturedHrStart = hr.SourceStartLine;
        int capturedHrEnd = hr.SourceEndLine;
        var node = new Div
        {
            Style = $"height:1px;width:100%;flex-shrink:0;background-color:{palette.SubtleBorder};margin:6px 0;{(isLiveEditor ? "cursor:text;" : string.Empty)}",
            OnClick = isLiveEditor
                ? e =>
                {
                    e.StopPropagation();
                    owner.BeginMarkdownInlineEditOnUi(capturedHrStart, capturedHrEnd);
                }
                : null,
        };
        node.Attributes["data-slot"] = "md-hr";
        node.Attributes["data-source-line"] = hr.SourceStartLine.ToString(CultureInfo.InvariantCulture);
        node.Attributes["data-source-end-line"] = hr.SourceEndLine.ToString(CultureInfo.InvariantCulture);
        return node;
    }

    private NodeList BuildInlineNodes(IReadOnlyList<MarkdownInline> inlines, InlineRenderContext ctx)
    {
        var nodes = new NodeList();
        AppendInlineNodes(inlines, ctx, nodes);
        return nodes;
    }

    private void AppendInlineNodes(IReadOnlyList<MarkdownInline> inlines, InlineRenderContext ctx, NodeList target)
    {
        for (int i = 0; i < inlines.Count; i++)
        {
            Node? leaf = inlines[i] switch
            {
                MarkdownTextInline text => BuildTextInline(text.Text, ctx),
                MarkdownCodeInline code => BuildCodeInline(code.Code, ctx),
                MarkdownStrongInline strong => AppendContainerInline(strong.Children, ctx with { Bold = true }, target),
                MarkdownEmphasisInline emphasis => AppendContainerInline(emphasis.Children, ctx with { Italic = true }, target),
                MarkdownStrikethroughInline strike => AppendContainerInline(strike.Children, ctx with { Strikethrough = true }, target),
                MarkdownLinkInline link => BuildLinkInline(link, ctx),
                MarkdownImageInline image => BuildImageInline(image, ctx),
            };
            if (leaf is not null)
                target.Add(leaf);
        }
    }

    private Node? AppendContainerInline(IReadOnlyList<MarkdownInline> children, InlineRenderContext ctx, NodeList target)
    {
        AppendInlineNodes(children, ctx, target);
        return null;
    }

    private static Node BuildTextInline(string text, InlineRenderContext ctx)
    {
        int weight = ctx.Bold ? 700 : ctx.BaseFontWeight;
        string color = ctx.InsideLink ? ctx.Palette.LinkText : ctx.BaseColor;
        string fontStyle = ctx.Italic ? "font-style:italic;" : string.Empty;
        string decoration = (ctx.Strikethrough, ctx.InsideLink) switch
        {
            (true, true) => "text-decoration:underline line-through;",
            (true, false) => "text-decoration:line-through;",
            (false, true) => "text-decoration:underline;",
            _ => string.Empty,
        };

        return new Text(text)
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"font-size:{ctx.FontSizePx:0.#}px;line-height:{ctx.LineHeightPx:0.#}px;font-weight:{weight};color:{color};{fontStyle}{decoration}min-width:0;max-width:100%;white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;"),
        };
    }

    private static Node BuildCodeInline(string code, InlineRenderContext ctx)
    {
        double codeSize = Math.Max(11.5, ctx.FontSizePx - 1.5);
        double codeLineHeight = Math.Max(18.0, ctx.LineHeightPx - 2.0);
        string color = ctx.InsideLink ? ctx.Palette.LinkText : ctx.Palette.InlineCodeText;
        string decoration = ctx.Strikethrough ? "text-decoration:line-through;" : string.Empty;

        var pill = new Text(code)
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"font-family:{MonoFontStack};font-size:{codeSize:0.#}px;line-height:{codeLineHeight:0.#}px;color:{color};background-color:{ctx.Palette.InlineCodeBg};border:1px solid {ctx.Palette.InlineCodeBorder};border-radius:4px;padding:1px 5px;margin:0 1px;{decoration}white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;"),
        };
        pill.Attributes["data-slot"] = "md-inline-code";
        return pill;
    }

    private Node BuildLinkInline(MarkdownLinkInline link, InlineRenderContext ctx)
    {
        var linkCtx = ctx with { InsideLink = true };
        var labelNodes = new NodeList();
        if (link.Label.Count > 0)
            AppendInlineNodes(link.Label, linkCtx, labelNodes);
        else
            labelNodes.Add(BuildTextInline(link.Url, linkCtx));

        var capturedUrl = link.Url;
        var labelText = MarkdownBlockParser.ExtractPlainText(link.Label);
        if (string.IsNullOrWhiteSpace(labelText))
            labelText = link.Url;

        var btn = new Button
        {
            Style = $"display:flex;flex-direction:row;flex-wrap:wrap;align-items:baseline;gap:0;padding:0;margin:0;border:none;background-color:transparent;cursor:pointer;color:{ctx.Palette.LinkText};min-width:0;max-width:100%;",
            OnClick = e =>
            {
                if (owner.IsMarkdownLiveEditorModeOnUi && (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
                    return;

                e.StopPropagation();
                owner.TriggerOpenMarkdownPreviewLinkFromUi(capturedUrl);
            },
            Children = labelNodes,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["data-slot"] = "md-link";
        btn.Attributes["data-url"] = link.Url;
        btn.Attributes["title"] = link.Url;
        btn.Attributes["aria-label"] = labelText;
        return btn;
    }

    private static Node BuildImageInline(MarkdownImageInline image, InlineRenderContext ctx)
    {
        var altLabel = string.IsNullOrWhiteSpace(image.Alt) ? image.Url : image.Alt;
        var pill = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:5px;padding:2px 8px;border-radius:4px;background-color:{ctx.Palette.ImagePillBg};border:1px solid {ctx.Palette.ImagePillBorder};max-width:100%;",
            Children =
            [
                new Svg(ArcIcons.File)
                {
                    Style = $"width:12px;height:12px;flex-shrink:0;pointer-events:none;color:{ctx.Palette.MutedText};",
                },
                new Text(altLabel)
                {
                    Style = $"font-size:12px;line-height:17px;color:{ctx.Palette.MutedText};white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;",
                },
            ],
        };
        pill.Attributes["data-slot"] = "md-image";
        pill.Attributes["data-url"] = image.Url;
        pill.Attributes["title"] = string.IsNullOrWhiteSpace(image.Url) ? altLabel : $"{altLabel} ({image.Url})";
        return pill;
    }

    private static Button BuildToolbarButton(
        string slot,
        string label,
        SvgDocument icon,
        MarkdownPreviewPalette palette,
        Action onClick)
    {
        var glyph = new Svg(icon)
        {
            Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{palette.ButtonText};",
        };
        var btn = new Button
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:5px;height:24px;padding:0 8px;border-radius:4px;cursor:pointer;background-color:{palette.ButtonBg};border:1px solid {palette.ButtonBorder};color:{palette.ButtonText};font-size:11.5px;line-height:16px;flex-shrink:0;",
            OnClick = _ => onClick(),
            Children =
            [
                glyph,
                new Text(label) { Style = $"font-size:11.5px;line-height:16px;color:{palette.ButtonText};white-space:nowrap;" },
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private static string ResolveThemeKind(string? themeId)
    {
        var trimmed = themeId?.Trim();
        if (string.Equals(trimmed, "Default Light Modern", StringComparison.OrdinalIgnoreCase))
            return "light";
        if (string.Equals(trimmed, "Default High Contrast", StringComparison.OrdinalIgnoreCase))
            return "hc";
        return "dark";
    }
}
