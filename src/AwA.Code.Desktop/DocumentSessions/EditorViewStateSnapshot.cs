using AwA.Arc;
using AwA.Code.Core;
using AwAUI;

namespace AwA.Code.Desktop;

/// <summary>
/// Explicit capability report for <see cref="EditorViewStateSnapshot"/> against the current
/// public surface of <c>AwA.Arc.CodeEditor</c> (including <c>CodeEditor.ViewState.cs</c>).
/// </summary>
internal sealed record EditorViewStateCapabilities(
    bool SelectionsSupported,
    bool ScrollPositionSupported,
    bool FoldingStateSupported,
    bool TextFocusEventSupported,
    string MissingArcApiNotes)
{
    public static EditorViewStateCapabilities Current { get; } = new(
        SelectionsSupported: true,
        ScrollPositionSupported: true,
        FoldingStateSupported: true,
        TextFocusEventSupported: true,
        MissingArcApiNotes: string.Empty);
}

/// <summary>
/// Per-view editor state captured before unmount/move/remount and restored on reattachment.
/// Wraps <see cref="CodeEditorViewState"/> (directed multi-selections, scroll position, and
/// collapsed folding ranges) alongside normalized <see cref="ExtensionSelection"/> state.
/// </summary>
internal sealed record EditorViewStateSnapshot(
    IReadOnlyList<ExtensionSelection> Selections,
    int? RevealLineNumber = null,
    CodeEditorViewState? ArcViewState = null)
{
    public static EditorViewStateSnapshot Empty { get; } = new([ExtensionSelection.Collapsed(1, 1)]);
}

/// <summary>
/// Immutable context-menu target snapshot captured at pointer-down on an <see cref="EditorPane"/>
/// before focus changes, allowing command/menu handlers to verify the exact target view/session/generation.
/// </summary>
internal sealed record EditorPaneContextRequest(
    EditorTab Tab,
    string EditorId,
    long SessionId,
    int ViewGeneration,
    Point Position,
    bool WasActiveView,
    bool IsReadOnly,
    bool HasSelection);
