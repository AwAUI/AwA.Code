using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core.Languages;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using EditorSelection = AwA.Arc.Editor.TextSelection;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Official VS Code 2-Pane Inline Peek View overlay component:
/// renders a pointer caret, blue-accented header bar with navigation &amp; panel hand-off buttons,
/// a left read-only syntax-highlighted <see cref="CodeEditor"/> preview pane with centered match selection,
/// and a right file-grouped tree with blue count pills, vertical tree guides, and inline match highlights.
/// </summary>
internal sealed class PeekViewOverlay(
    Workbench owner,
    PeekViewSession session,
    bool useDarkModernPalette) : Component
{
    private const double PeekTotalHeightPx = 312.0;
    private const double DoubleClickWindowMs = 450.0;
    private const float DoubleClickMaxDistancePx = 10f;

    private readonly Ref<Element> rootRef = new();
    private Workbench owner = owner;
    private PeekViewSession session = session;
    private bool useDarkModernPalette = useDarkModernPalette;

    private CodeEditor? mountedPreviewEditor;
    private string? mountedPreviewFileKey;
    private PeekResultItem? currentSelectedItem;

    private TimeSpan lastPreviewClickTime;
    private Point lastPreviewClickPos;
    private int lastTreeClickIndex = -1;
    private TimeSpan lastTreeClickTime;

    protected override bool CanAdoptProps(Component other) =>
        other is PeekViewOverlay next &&
        ReferenceEquals(owner, next.owner) &&
        session.SessionId == next.session.SessionId;

    protected override bool PropsEqual(Component other) =>
        other is PeekViewOverlay next &&
        ReferenceEquals(owner, next.owner) &&
        ReferenceEquals(session, next.session) &&
        useDarkModernPalette == next.useDarkModernPalette;

    protected override void AdoptProps(Component other)
    {
        var next = (PeekViewOverlay)other;
        owner = next.owner;
        session = next.session;
        useDarkModernPalette = next.useDarkModernPalette;
    }

    protected override void OnMount()
    {
        rootRef.Current?.Focus();
    }

    protected override void OnUnmount()
    {
        mountedPreviewEditor = null;
        mountedPreviewFileKey = null;
        currentSelectedItem = null;
    }

    private void HandleKeyDownCapture(KeyEvent e)
    {
        switch (e.PhysicalKey)
        {
            case PhysicalKey.ArrowDown:
                e.PreventDefault();
                e.StopPropagation();
                owner.StepPeekItemOnUi(+1);
                break;

            case PhysicalKey.ArrowUp:
                e.PreventDefault();
                e.StopPropagation();
                owner.StepPeekItemOnUi(-1);
                break;

            case PhysicalKey.F4:
                e.PreventDefault();
                e.StopPropagation();
                owner.StepPeekItemOnUi((e.Modifiers & KeyModifiers.Shift) != 0 ? -1 : +1);
                break;

            case PhysicalKey.Enter:
                e.PreventDefault();
                e.StopPropagation();
                owner.TriggerConfirmPeekSelectionFromUi();
                break;

            case PhysicalKey.Escape:
                e.PreventDefault();
                e.StopPropagation();
                owner.ClosePeekViewOnUi(restoreEditorFocus: true);
                break;
        }
    }

    private void HandlePreviewPointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        if (lastPreviewClickTime != default &&
            Math.Abs((e.Timestamp - lastPreviewClickTime).TotalMilliseconds) <= DoubleClickWindowMs &&
            Math.Abs(e.Position.X - lastPreviewClickPos.X) + Math.Abs(e.Position.Y - lastPreviewClickPos.Y) <= DoubleClickMaxDistancePx)
        {
            lastPreviewClickTime = default;
            e.PreventDefault();
            e.StopPropagation();
            owner.TriggerConfirmPeekSelectionFromUi();
            return;
        }

        lastPreviewClickTime = e.Timestamp;
        lastPreviewClickPos = e.Position;
    }

    private void HandleTreeItemClick(PointerEvent e, int flatIndex)
    {
        if (lastTreeClickIndex == flatIndex &&
            lastTreeClickTime != default &&
            Math.Abs((e.Timestamp - lastTreeClickTime).TotalMilliseconds) <= DoubleClickWindowMs)
        {
            lastTreeClickIndex = -1;
            lastTreeClickTime = default;
            owner.TriggerConfirmPeekSelectionFromUi(flatIndex);
            return;
        }

        lastTreeClickIndex = flatIndex;
        lastTreeClickTime = e.Timestamp;
        owner.SelectPeekItemOnUi(flatIndex);
    }

    private void HandlePreviewEditorReady(CodeEditor editor, string fileKey)
    {
        mountedPreviewEditor = editor;
        mountedPreviewFileKey = fileKey;
        if (currentSelectedItem is { } item)
            ApplyPreviewSelection(editor, item);
    }

    private static void ApplyPreviewSelection(CodeEditor editor, PeekResultItem item)
    {
        if (editor.Document is not { IsDisposed: false } doc)
            return;

        int lineCount = Math.Max(1, doc.LineCount);
        int startLine = Math.Clamp(item.StartLineNumber, 1, lineCount);
        var startLineText = doc.GetLineContent(startLine);
        int startCol = Math.Clamp(item.StartColumn, 1, startLineText.Length + 1);

        int endLine = Math.Clamp(item.EndLineNumber, startLine, lineCount);
        var endLineText = endLine == startLine ? startLineText : doc.GetLineContent(endLine);
        int endCol = endLine == startLine
            ? Math.Clamp(Math.Max(startCol, item.EndColumn), startCol, endLineText.Length + 1)
            : Math.Clamp(item.EndColumn, 1, endLineText.Length + 1);

        var selection = new EditorSelection(startLine, startCol, endLine, endCol);
        var range = new TextRange(startLine, startCol, endLine, endCol);
        editor.SetSelections([selection], "peek.preview");
        editor.RevealRangeInCenter(range);
    }

    private (double TopPx, double CaretLeftPx) ComputePlacement()
    {
        var sourceEditor = session.SourceTab.View;
        var viewState = sourceEditor?.CaptureViewState();
        double fontSize = sourceEditor is not null && sourceEditor.FontSize > 0 ? sourceEditor.FontSize : 13.0;
        double lineHeight = sourceEditor is not null && sourceEditor.LineHeightPx > 0
            ? sourceEditor.LineHeightPx
            : Math.Max(19.0, fontSize * 1.45);
        double charWidth = Math.Max(7.0, fontSize * 0.6);

        int firstVisibleLine = viewState?.FirstVisiblePosition.LineNumber ?? 1;
        double deltaTop = viewState?.FirstVisibleLineDeltaTop ?? 0.0;
        int relativeLines = Math.Max(0, session.AnchorPosition.LineNumber - firstVisibleLine);
        double anchorBottomY = (relativeLines + 1) * lineHeight - deltaTop + 8.0;

        double paneWidth = 0;
        double paneHeight = 0;
        if (session.SourceTab.Group.Bounds.Current is { } groupEl)
        {
            var rect = groupEl.GetBoundingClientRect();
            if (rect.Width > 0) paneWidth = rect.Width;
            if (rect.Height > 0) paneHeight = Math.Max(0, rect.Height - 57.0); // subtract tab strip + breadcrumbs
        }

        double topPx;
        if (paneHeight > PeekTotalHeightPx + 28.0)
        {
            topPx = Math.Clamp(anchorBottomY, 24.0, paneHeight - PeekTotalHeightPx - 8.0);
        }
        else if (paneHeight > 0)
        {
            topPx = Math.Max(4.0, paneHeight - Math.Min(PeekTotalHeightPx, paneHeight - 8.0) - 4.0);
        }
        else
        {
            topPx = Math.Clamp(anchorBottomY, 24.0, 200.0);
        }

        double scrollLeft = viewState?.ScrollLeft ?? 0.0;
        double rawCaretX = 64.0 + Math.Max(0, session.AnchorPosition.Column - 1) * charWidth - scrollLeft;
        double maxCaretX = paneWidth > 380.0 ? paneWidth - 340.0 : 320.0;
        double caretLeftPx = Math.Clamp(rawCaretX, 44.0, Math.Max(64.0, maxCaretX));

        return (topPx, caretLeftPx);
    }

    protected override Node Build()
    {
        if (owner.ActivePeekViewState.Value is { } liveSession &&
            liveSession.SessionId == session.SessionId)
        {
            session = liveSession;
        }

        if (session.FlatItems.Count == 0)
            return new Fragment();

        int selectedIndex = Math.Clamp(session.SelectedIndex, 0, session.FlatItems.Count - 1);
        var selected = session.FlatItems[selectedIndex];
        var selectedFileKey = Workbench.BuildPeekFileKey(selected.Uri, selected.FilePath);
        currentSelectedItem = selected;

        UseEffect(() =>
        {
            if (mountedPreviewEditor is { } ed &&
                string.Equals(mountedPreviewFileKey, selectedFileKey, StringComparison.Ordinal))
            {
                ApplyPreviewSelection(ed, selected);
            }
            return null;
        }, session.SessionId, selectedIndex, selected.FilePath, selected.StartLineNumber, selected.StartColumn, selected.EndLineNumber, selected.EndColumn);

        var (topPx, caretLeftPx) = ComputePlacement();

        // 1. Upward pointer caret
        var caret = new Div
        {
            Class = "wb-peek-caret",
            Style = string.Create(CultureInfo.InvariantCulture, $"left:{caretLeftPx:0.#}px;"),
        };
        caret.Attributes["data-slot"] = "peek-caret";

        // 2. Header bar
        var headerInfoChildren = new NodeList();
        var fileNameNode = new Text(selected.FileName) { Class = "wb-peek-header-filename" };
        fileNameNode.Attributes["data-slot"] = "peek-header-filename";
        headerInfoChildren.Add(fileNameNode);

        if (!string.IsNullOrWhiteSpace(selected.RelativeDir))
        {
            var dirNode = new Text(selected.RelativeDir) { Class = "wb-peek-header-dir wb-truncate" };
            dirNode.Attributes["data-slot"] = "peek-header-dir";
            headerInfoChildren.Add(dirNode);
        }

        var countText = string.Create(CultureInfo.InvariantCulture, $"- {session.KindLabel} ({session.FlatItems.Count})");
        var countNode = new Text(countText) { Class = "wb-peek-header-count" };
        countNode.Attributes["data-slot"] = "peek-header-count";
        headerInfoChildren.Add(countNode);

        if (selected.IsMetadata)
        {
            var metaBadge = new Text("[from metadata]") { Class = "wb-metadata-badge" };
            headerInfoChildren.Add(metaBadge);
        }

        var prevBtn = Workbench.ActionButton(
            "上一项 (Shift+F4)",
            "wb-tool",
            () => owner.StepPeekItemOnUi(-1),
            Workbench.Glyph(ArcIcons.ArrowUp, 13));
        prevBtn.Attributes["data-slot"] = "peek-prev";

        var nextBtn = Workbench.ActionButton(
            "下一项 (F4)",
            "wb-tool",
            () => owner.StepPeekItemOnUi(+1),
            Workbench.Glyph(ArcIcons.ArrowDown, 13));
        nextBtn.Attributes["data-slot"] = "peek-next";

        var openPanelBtn = Workbench.ActionButton(
            "在底部引用面板打开",
            "wb-tool",
            owner.OpenPeekResultsInBottomPanelOnUi,
            Workbench.Glyph(ArcIcons.ExternalLink, 13));
        openPanelBtn.Attributes["data-slot"] = "peek-open-panel";

        var closeBtn = Workbench.ActionButton(
            "关闭速览 (Esc)",
            "wb-tool",
            () => owner.ClosePeekViewOnUi(restoreEditorFocus: true),
            Workbench.Glyph(ArcIcons.X, 13));
        closeBtn.Attributes["data-slot"] = "peek-close";

        var header = new Div
        {
            Class = "wb-peek-header",
            Children =
            [
                new Div { Class = "wb-peek-header-info", Children = headerInfoChildren },
                new Div
                {
                    Class = "wb-peek-header-actions",
                    Children = [prevBtn, nextBtn, openPanelBtn, closeBtn],
                },
            ],
        };
        header.Attributes["data-slot"] = "peek-header";

        // 3. Left read-only syntax-highlighted CodeEditor preview pane
        var previewDoc = owner.GetOrLoadPeekPreviewDocumentOnUi(selected.Uri, selected.FilePath, selected.IsMetadata);
        var sourceSettings = session.SourceTab.Settings.Peek();
        var zoomScale = owner.EffectiveZoomScaleOnUi;
        var effectiveFontSize = Math.Abs(zoomScale - 1.0) < 0.0005
            ? sourceSettings.FontSize
            : Math.Clamp(Math.Round(sourceSettings.FontSize * zoomScale, 2), 6, 100);
        var effectiveFontFamily = sourceSettings.FontFamily ?? CodeFontPreferences.DefaultFontFamilies;

        Node previewContent;
        if (previewDoc is not null && !previewDoc.IsDisposed)
        {
            var capturedKey = selectedFileKey;
            previewContent = new CodeEditor(previewDoc)
            {
                Key = $"peek-preview:{session.SessionId}:{selected.FilePath}",
                IsReadOnly = true,
                Borderless = true,
                ShowMinimap = false,
                ShowCodeLens = false,
                StickyScroll = true,
                UseVsCodeDarkModernPalette = useDarkModernPalette,
                WordWrap = false,
                HoverEnabled = false,
                QuickSuggestions = false,
                SuggestOnTriggerCharacters = false,
                ShowLineNumbers = true,
                FontSize = effectiveFontSize,
                LineHeightPx = sourceSettings.LineHeightPx,
                FontFamily = effectiveFontFamily,
                InlineStyle = "flex:1;width:100%;height:100%;min-height:0;border-width:0;border-radius:0",
                OnReady = editor => HandlePreviewEditorReady(editor, capturedKey),
            };
        }
        else
        {
            previewContent = new Div
            {
                Class = "wb-peek-preview-empty",
                Children = [new Text("无法加载预览内容。")],
            };
        }

        var previewPane = new Div
        {
            Class = "wb-peek-preview-pane",
            OnPointerDownCapture = HandlePreviewPointerDown,
            Children = [previewContent],
        };
        previewPane.Attributes["data-slot"] = "peek-preview-pane";
        previewPane.Attributes["data-preview-file"] = selected.FileName;
        previewPane.Attributes["data-preview-line"] = selected.StartLineNumber.ToString(CultureInfo.InvariantCulture);

        // 4. Right grouped tree pane
        var treeChildren = new NodeList();
        int flatIdx = 0;
        for (int g = 0; g < session.Groups.Count; g++)
        {
            var group = session.Groups[g];
            bool isExpanded = session.ExpandedFileKeys.Contains(group.FileKey);
            var capturedFileKey = group.FileKey;

            var groupRowChildren = new NodeList
            {
                Workbench.Glyph(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight, 13),
                Workbench.FileIcon(group.FileName),
                new Text(group.FileName) { Class = "wb-peek-group-name" },
            };

            if (!string.IsNullOrWhiteSpace(group.RelativeDir))
                groupRowChildren.Add(new Text(group.RelativeDir) { Class = "wb-peek-group-dir wb-truncate" });

            var countBadge = new Div
            {
                Class = "wb-peek-count-badge",
                Children = [new Text(group.Items.Count.ToString(CultureInfo.InvariantCulture))],
            };
            countBadge.Attributes["data-slot"] = "peek-file-count-badge";
            groupRowChildren.Add(countBadge);

            var groupRow = new Button
            {
                Key = $"peek-grp:{session.SessionId}:{group.FileKey}",
                Class = "wb-button wb-peek-file-group",
                OnClick = _ => owner.TogglePeekFileGroupOnUi(capturedFileKey),
                Children = groupRowChildren,
            };
            groupRow.Attributes["type"] = "button";
            groupRow.Attributes["data-slot"] = "peek-file-group";
            groupRow.Attributes["data-file"] = group.FileName;
            groupRow.Attributes["data-file-key"] = group.FileKey;
            groupRow.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
            groupRow.Attributes["title"] = string.IsNullOrWhiteSpace(group.RelativeDir)
                ? group.FileName
                : $"{group.FileName} ({group.RelativeDir})";
            treeChildren.Add(groupRow);

            if (isExpanded && group.Items.Count > 0)
            {
                var itemNodes = new NodeList(group.Items.Count);
                for (int i = 0; i < group.Items.Count; i++)
                {
                    var item = group.Items[i];
                    int capturedFlatIdx = flatIdx + i;
                    bool isSelected = capturedFlatIdx == selectedIndex;

                    var codePreview = new Div
                    {
                        Class = "wb-peek-item-code",
                        Children = BuildHighlightedLineNodes(item),
                    };

                    var itemRow = new Button
                    {
                        Key = $"peek-item:{session.SessionId}:{capturedFlatIdx}",
                        Class = isSelected
                            ? "wb-button wb-peek-result-item wb-peek-result-item-selected"
                            : "wb-button wb-peek-result-item",
                        OnClick = e => HandleTreeItemClick(e, capturedFlatIdx),
                        Children = [codePreview],
                    };
                    itemRow.Attributes["type"] = "button";
                    itemRow.Attributes["data-slot"] = "peek-result-item";
                    itemRow.Attributes["data-index"] = capturedFlatIdx.ToString(CultureInfo.InvariantCulture);
                    itemRow.Attributes["data-selected"] = isSelected ? "true" : "false";
                    itemRow.Attributes["data-file"] = item.FileName;
                    itemRow.Attributes["data-line"] = item.StartLineNumber.ToString(CultureInfo.InvariantCulture);
                    itemRow.Attributes["title"] = $"{item.FileName}:{item.StartLineNumber}:{item.StartColumn} — {item.LineText}";
                    itemNodes.Add(itemRow);
                }

                treeChildren.Add(new Div
                {
                    Key = $"peek-grp-children:{session.SessionId}:{group.FileKey}",
                    Class = "wb-peek-group-children",
                    Children = itemNodes,
                });
            }

            flatIdx += group.Items.Count;
        }

        var treePane = new Div
        {
            Class = "wb-peek-tree-pane",
            Children = treeChildren,
        };
        treePane.Attributes["data-slot"] = "peek-tree-pane";

        var body = new Div
        {
            Class = "wb-peek-body",
            Children = [previewPane, treePane],
        };

        var root = new Div
        {
            Ref = rootRef,
            TabIndex = 0,
            Class = "wb-peek-view",
            Style = string.Create(CultureInfo.InvariantCulture, $"top:{topPx:0.#}px;"),
            OnKeyDownCapture = HandleKeyDownCapture,
            OnPointerDown = e => e.StopPropagation(),
            Children = [caret, header, body],
        };
        root.Attributes["data-slot"] = "vscode-peek-view";
        root.Attributes["data-session-id"] = session.SessionId.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-selected-index"] = selectedIndex.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-total-count"] = session.FlatItems.Count.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-kind"] = session.KindLabel;
        return root;
    }

    private static NodeList BuildHighlightedLineNodes(PeekResultItem item)
    {
        var nodes = new NodeList();
        var line = item.LineText;
        if (string.IsNullOrEmpty(line))
        {
            nodes.Add(new Text(string.Create(CultureInfo.InvariantCulture, $"第 {item.StartLineNumber} 行")));
            return nodes;
        }

        int hlStart = Math.Clamp(item.MatchStartOffset, 0, line.Length);
        int hlLen = Math.Clamp(item.MatchLength, 0, line.Length - hlStart);

        if (hlLen <= 0)
        {
            nodes.Add(new Text(line));
            return nodes;
        }

        if (hlStart > 0)
            nodes.Add(new Text(line[..hlStart]));

        var highlight = new Text(line.Substring(hlStart, hlLen))
        {
            Class = "wb-peek-match-highlight",
        };
        highlight.Attributes["data-slot"] = "peek-match-highlight";
        nodes.Add(highlight);

        if (hlStart + hlLen < line.Length)
            nodes.Add(new Text(line[(hlStart + hlLen)..]));

        return nodes;
    }
}
