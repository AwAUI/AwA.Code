using AwA.Code.Core;

namespace AwA.Code.Desktop;

public enum QuickInputValidationSeverity
{
    None = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

public sealed record QuickInputValidationMessage(
    string Message,
    QuickInputValidationSeverity Severity = QuickInputValidationSeverity.Error)
{
    public bool IsBlocking => Severity == QuickInputValidationSeverity.Error && !string.IsNullOrEmpty(Message);
}

public readonly record struct QuickInputOptional<T>
{
    public bool IsSpecified { get; }
    public T Value { get; }

    private QuickInputOptional(bool isSpecified, T value)
    {
        IsSpecified = isSpecified;
        Value = value;
    }

    public static QuickInputOptional<T> Unchanged => default;

    public static QuickInputOptional<T> Set(T value) => new(true, value);

    public static implicit operator QuickInputOptional<T>(T value) => Set(value);
}

public sealed record QuickInputButton(
    int Handle,
    string? Tooltip = null,
    string? IconId = null,
    bool IsBack = false)
{
    public const int BackButtonHandle = -1;

    public bool EffectiveIsBack => IsBack || Handle == BackButtonHandle;
}

public sealed record QuickInputBoxOptions(
    string? Title = null,
    string? Prompt = null,
    string? PlaceHolder = null,
    string? Value = null,
    int? ValueSelectionStart = null,
    int? ValueSelectionEnd = null,
    bool Password = false,
    bool IgnoreFocusOut = false,
    int? Step = null,
    int? TotalSteps = null,
    bool Enabled = true,
    bool Busy = false,
    QuickInputValidationMessage? ValidationMessage = null,
    IReadOnlyList<QuickInputButton>? Buttons = null);

public sealed record QuickInputBoxResult(bool Accepted, string? Value = null)
{
    public static QuickInputBoxResult Cancelled { get; } = new(false, null);

    public static QuickInputBoxResult Accept(string value) => new(true, value ?? "");
}

public sealed record QuickInputPickItem(
    int? Handle,
    string Label,
    bool IsSeparator = false,
    string? Description = null,
    string? Detail = null,
    bool Picked = false,
    bool AlwaysShow = false,
    Uri? ResourceUri = null,
    IReadOnlyList<QuickInputButton>? Buttons = null)
{
    public static QuickInputPickItem FromExtensionItem(ExtensionQuickPickItem item) => new(
        Handle: item.Handle,
        Label: item.Label,
        IsSeparator: item.IsSeparator,
        Description: item.Description,
        Detail: item.Detail,
        Picked: item.Picked,
        AlwaysShow: item.AlwaysShow,
        ResourceUri: item.ResourceUri);
}

public sealed record QuickInputPickPatch
{
    public required int Id { get; init; }
    public long Generation { get; init; }
    public bool? Visible { get; init; }
    public QuickInputOptional<string?> Title { get; init; }
    public QuickInputOptional<string?> Placeholder { get; init; }
    public QuickInputOptional<string?> Prompt { get; init; }
    public QuickInputOptional<string> Value { get; init; }
    public QuickInputOptional<int?> Step { get; init; }
    public QuickInputOptional<int?> TotalSteps { get; init; }
    public bool? Busy { get; init; }
    public bool? Enabled { get; init; }
    public bool? IgnoreFocusOut { get; init; }
    public bool? CanSelectMany { get; init; }
    public bool? MatchOnDescription { get; init; }
    public bool? MatchOnDetail { get; init; }
    public bool? SortByLabel { get; init; }
    public bool? KeepScrollPosition { get; init; }
    public QuickInputOptional<IReadOnlyList<QuickInputPickItem>> Items { get; init; }
    public QuickInputOptional<IReadOnlyList<int>> ActiveItemHandles { get; init; }
    public QuickInputOptional<IReadOnlyList<int>> SelectedItemHandles { get; init; }
    public QuickInputOptional<IReadOnlyList<QuickInputButton>> Buttons { get; init; }
    public QuickInputOptional<QuickInputValidationMessage?> ValidationMessage { get; init; }
}

public sealed class QuickInputPickCallbacks
{
    public Func<int, string, CancellationToken, Task>? OnDidChangeValueAsync { get; init; }
    public Func<int, CancellationToken, Task>? OnDidAcceptAsync { get; init; }
    public Func<int, IReadOnlyList<int>, CancellationToken, Task>? OnDidChangeActiveAsync { get; init; }
    public Func<int, IReadOnlyList<int>, CancellationToken, Task>? OnDidChangeSelectionAsync { get; init; }
    public Func<int, int, CancellationToken, Task>? OnDidTriggerButtonAsync { get; init; }
    public Func<int, int, int, CancellationToken, Task>? OnDidTriggerItemButtonAsync { get; init; }
    public Func<int, CancellationToken, Task>? OnDidHideAsync { get; init; }
}

/// <summary>
/// Closed hierarchy representing the single active QuickInput overlay in a <see cref="Workbench"/> window.
/// Enforces mutual exclusion across <c>showQuickPick</c>, <c>showInputBox</c>, and <c>createQuickPick</c>
/// with exhaustive C# 15 switch matching.
/// </summary>
internal closed record class QuickInputOverlayState
{
    public abstract long Generation { get; }
    public abstract string? Title { get; }
    public abstract bool IsBusy { get; }
    public abstract void CancelFromHost();
}

internal sealed record QuickPickSessionOverlay(Workbench.QuickPickController Controller) : QuickInputOverlayState
{
    public override long Generation => Controller.Generation;
    public override string? Title => Controller.Options.Title;
    public override bool IsBusy => Controller.IsLoading.Peek();
    public override void CancelFromHost() => Controller.CancelFromHost();
}

internal sealed record InputBoxOverlayState(Workbench.InputBoxController Controller) : QuickInputOverlayState
{
    public override long Generation => Controller.Generation;
    public override string? Title => Controller.Title.Peek();
    public override bool IsBusy => Controller.Busy.Peek() || Controller.IsValidating.Peek();
    public override void CancelFromHost() => Controller.CancelFromHost();
}

internal sealed record ImperativeQuickPickOverlayState(Workbench.ImperativeQuickPickController Controller) : QuickInputOverlayState
{
    public override long Generation => Controller.Generation;
    public override string? Title => Controller.Title.Peek();
    public override bool IsBusy => Controller.Busy.Peek();
    public override void CancelFromHost() => Controller.DisposeFromHost();
}
