using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Editing;

namespace AwA.Code.Desktop;

/// <summary>
/// Structured result returned by <see cref="Workbench.ApplyLspWorkspaceEditAsync"/> for cross-file LSP edits,
/// including any previously unopened workspace files opened as dirty working copies without silent disk writes.
/// </summary>
public sealed record LspWorkspaceEditApplyResult(
    bool Applied,
    string? FailureReason,
    IReadOnlyList<Uri> ModifiedFiles,
    IReadOnlyList<Uri> OpenedUnopenedFiles,
    int TotalEditCount,
    WorkspaceEditPreviewPlan? Preview,
    int? FailedOperationIndex = null)
{
    public static LspWorkspaceEditApplyResult Rejected(
        string failureReason,
        WorkspaceEditPreviewPlan? preview = null,
        int? failedOperationIndex = null) =>
        new(
            Applied: false,
            FailureReason: failureReason,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            TotalEditCount: 0,
            Preview: preview,
            FailedOperationIndex: failedOperationIndex);

    public static LspWorkspaceEditApplyResult Empty(WorkspaceEditPreviewPlan? preview = null) =>
        new(
            Applied: true,
            FailureReason: null,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            TotalEditCount: 0,
            Preview: preview);
}

/// <summary>
/// Structured result returned by <see cref="Workbench.ApplyLspRenameAsync"/> and interactive rename commits.
/// </summary>
public sealed record LspRenameExecutionResult(
    bool Applied,
    string? RejectReason,
    IReadOnlyList<Uri> ModifiedFiles,
    IReadOnlyList<Uri> OpenedUnopenedFiles,
    int TotalEditCount)
{
    public static LspRenameExecutionResult Rejected(string rejectReason) =>
        new(
            Applied: false,
            RejectReason: rejectReason,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            TotalEditCount: 0);
}

/// <summary>
/// Structured result returned by <see cref="Workbench.ApplyLspCodeActionAsync"/> and interactive code action execution.
/// </summary>
public sealed record LspCodeActionApplyResult(
    bool Applied,
    string? FailureReason,
    IReadOnlyList<Uri> ModifiedFiles,
    IReadOnlyList<Uri> OpenedUnopenedFiles,
    int TotalEditCount,
    bool CommandExecuted = false,
    LanguageClientCodeAction? ResolvedAction = null,
    LspWorkspaceEditApplyResult? EditResult = null)
{
    public static LspCodeActionApplyResult Failed(
        string failureReason,
        LanguageClientCodeAction? resolvedAction = null,
        LspWorkspaceEditApplyResult? editResult = null) =>
        new(
            Applied: false,
            FailureReason: failureReason,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            TotalEditCount: 0,
            CommandExecuted: false,
            ResolvedAction: resolvedAction,
            EditResult: editResult);
}
