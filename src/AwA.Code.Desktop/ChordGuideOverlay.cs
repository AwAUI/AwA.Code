using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Commands;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Active second-stroke continuation command displayed inside the floating Chord Shortcut Live Guide overlay.
/// </summary>
public sealed record ChordGuideContinuationItem(
    string CommandId,
    string Title,
    string SecondStrokeLabel,
    KeyStroke SecondStroke,
    IReadOnlyList<object?>? Arguments = null);

/// <summary>
/// Theme-reactive palette for the floating Chord Shortcut Guide card.
/// </summary>
internal readonly record struct ChordGuidePalette(
    string SurfaceBg,
    string HeaderBg,
    string Border,
    string Accent,
    string Text,
    string TextMuted,
    string KeyBg,
    string KeyBorder,
    string KeyText,
    string Shadow)
{
    public static readonly ChordGuidePalette DarkModern = new(
        SurfaceBg: "#252526",
        HeaderBg: "#1e1e1e",
        Border: "#454545",
        Accent: "#0078d4",
        Text: "#d4d4d4",
        TextMuted: "#9d9d9d",
        KeyBg: "#333337",
        KeyBorder: "#4f4f56",
        KeyText: "#ffffff",
        Shadow: "0 8px 24px rgba(0, 0, 0, 0.48)");

    public static readonly ChordGuidePalette LightModern = new(
        SurfaceBg: "#ffffff",
        HeaderBg: "#f3f3f3",
        Border: "#d4d4d4",
        Accent: "#005fb8",
        Text: "#1f1f1f",
        TextMuted: "#616161",
        KeyBg: "#ececec",
        KeyBorder: "#cccccc",
        KeyText: "#1f1f1f",
        Shadow: "0 8px 22px rgba(0, 0, 0, 0.16)");

    public static readonly ChordGuidePalette HighContrast = new(
        SurfaceBg: "#000000",
        HeaderBg: "#000000",
        Border: "#6fc3df",
        Accent: "#f38518",
        Text: "#ffffff",
        TextMuted: "#e5e5e5",
        KeyBg: "#000000",
        KeyBorder: "#6fc3df",
        KeyText: "#ffffff",
        Shadow: "none");

    public static ChordGuidePalette ForThemeKind(string themeKind) => themeKind switch
    {
        "light" => LightModern,
        "hc" => HighContrast,
        _ => DarkModern,
    };
}

/// <summary>
/// Floating bottom-right VS Code Chord Shortcut Live Guide card shown whenever a 2-step keybinding chord
/// prefix is pending. Lists all context-active second-stroke continuations and lets users click any row to invoke immediately.
/// </summary>
internal sealed partial class ChordGuideOverlayComponent(Workbench owner) : Component
{
    private const int MaxVisibleGuideRows = 16;

    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is ChordGuideOverlayComponent next && ReferenceEquals(owner, next.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((ChordGuideOverlayComponent)other).owner;

    protected override Node Build()
    {
        var hint = owner.PendingChordHintState.Value;
        _ = owner.KeybindingsRevisionState.Value;
        _ = owner.AppearanceRevisionState.Value;

        if (string.IsNullOrEmpty(hint))
            return new Fragment();

        var continuations = owner.GetPendingChordContinuationsOnUi(out var firstStrokeLabel);
        if (continuations.Count == 0)
            return new Fragment();

        var themeKind = Workbench.ResolveTerminalThemeKind(owner.EffectiveColorThemeIdOnUi);
        var palette = ChordGuidePalette.ForThemeKind(themeKind);

        var closeBtn = new Button
        {
            Class = "wb-button wb-tool",
            Style = $"width:20px;height:20px;justify-content:center;border-radius:3px;color:{palette.TextMuted};",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.CancelChordGuideOnUi();
            },
            Children = [Workbench.Glyph(ArcIcons.X, 12)],
        };
        closeBtn.Attributes["type"] = "button";
        closeBtn.Attributes["title"] = owner.L("chord.cancelTitle");
        closeBtn.Attributes["aria-label"] = owner.L("chord.cancel");
        closeBtn.Attributes["data-slot"] = "chord-guide-close";

        var headerTitle = new Text(owner.L("chord.waiting", firstStrokeLabel))
        {
            Class = "wb-truncate",
            Style = $"font-size:11px;font-weight:600;color:{palette.Text};",
        };
        headerTitle.Attributes["data-slot"] = "chord-guide-title";

        var header = new Div
        {
            Class = "wb-chord-guide-header",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;height:26px;flex-shrink:0;padding:0 8px;background:{palette.HeaderBg};border-bottom:1px solid {palette.Border};",
            Children =
            [
                Workbench.Glyph(ArcIcons.Keyboard, 13),
                headerTitle,
                new Div { Class = "wb-fill" },
                closeBtn,
            ],
        };
        header.Attributes["data-slot"] = "chord-guide-header";

        int visibleCount = Math.Min(continuations.Count, MaxVisibleGuideRows);
        var rowNodes = new NodeList(visibleCount);
        for (int i = 0; i < visibleCount; i++)
        {
            var item = continuations[i];
            var captured = item;

            var keyBadge = new Div
            {
                Class = "wb-chord-guide-key",
                Style = $"display:inline-flex;align-items:center;justify-content:center;min-width:24px;height:18px;padding:0 6px;border-radius:3px;background:{palette.KeyBg};border:1px solid {palette.KeyBorder};color:{palette.KeyText};font-size:11px;font-weight:600;flex-shrink:0;",
                Children = [new Text(item.SecondStrokeLabel)],
            };
            keyBadge.Attributes["data-slot"] = "chord-guide-key";

            var titleText = new Text(item.Title)
            {
                Class = "wb-truncate",
                Style = $"font-size:12px;color:{palette.Text};flex:1;min-width:0;",
            };

            var rowBtn = new Button
            {
                Key = $"chord-item:{item.CommandId}:{item.SecondStrokeLabel}",
                Class = "wb-button wb-chord-guide-item",
                Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;height:24px;padding:0 8px;border-radius:3px;color:{palette.Text};",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.InvokeChordGuideContinuationOnUi(captured);
                },
                Children = [keyBadge, titleText],
            };
            rowBtn.Attributes["type"] = "button";
            rowBtn.Attributes["title"] = $"{firstStrokeLabel} {item.SecondStrokeLabel} · {item.Title}";
            rowBtn.Attributes["aria-label"] = $"{item.SecondStrokeLabel}: {item.Title}";
            rowBtn.Attributes["data-slot"] = "chord-guide-item";
            rowBtn.Attributes["data-command-id"] = item.CommandId;
            rowBtn.Attributes["data-second-stroke"] = item.SecondStrokeLabel;
            rowNodes.Add(rowBtn);
        }

        var list = new Div
        {
            Class = "wb-chord-guide-list",
            Style = "display:flex;flex-direction:column;gap:1px;padding:4px;max-height:248px;overflow-y:auto;overflow-x:hidden;",
            Children = rowNodes,
        };
        list.Attributes["data-slot"] = "chord-guide-list";

        var footer = new Div
        {
            Class = "wb-chord-guide-footer",
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:20px;padding:0 8px;border-top:1px solid {palette.Border};background:{palette.HeaderBg};font-size:10px;color:{palette.TextMuted};flex-shrink:0;",
            Children =
            [
                new Text(owner.L("chord.clickToRun")),
                new Text(owner.L("chord.escToCancel")),
            ],
        };

        var card = new Div
        {
            Class = "wb-chord-guide-overlay",
            Style = $"position:fixed;right:14px;bottom:30px;z-index:88;min-width:264px;max-width:380px;display:flex;flex-direction:column;background:{palette.SurfaceBg};border:1px solid {palette.Border};border-top:2px solid {palette.Accent};border-radius:5px;box-shadow:{palette.Shadow};color:{palette.Text};overflow:hidden;",
            OnPointerDown = e => e.StopPropagation(),
            Children = [header, list, footer],
        };
        card.Attributes["data-slot"] = "chord-guide-overlay";
        card.Attributes["data-theme"] = themeKind;
        card.Attributes["data-first-stroke"] = firstStrokeLabel;
        card.Attributes["data-count"] = continuations.Count.ToString(CultureInfo.InvariantCulture);
        return card;
    }
}

public sealed partial class Workbench
{
    internal State<string?> PendingChordHintState => pendingChordHint;

    /// <summary>
    /// Builds the reactive floating Chord Shortcut Live Guide overlay component for mounting in <c>Workbench.Layout.cs</c>.
    /// </summary>
    internal Node BuildChordGuideOverlayOnUi() => new ChordGuideOverlayComponent(this);

    /// <summary>
    /// Returns all currently active second-stroke chord continuations matching the live pending first stroke and context.
    /// </summary>
    public IReadOnlyList<ChordGuideContinuationItem> GetActiveChordContinuationsOnUi() =>
        GetPendingChordContinuationsOnUi(out _);

    internal IReadOnlyList<ChordGuideContinuationItem> GetPendingChordContinuationsOnUi(out string firstStrokeLabel)
    {
        var svc = CommandService;
        var keybindings = svc.Keybindings;
        var platform = keybindings.HostPlatform;

        KeyStroke firstStroke;
        if (keybindings.CurrentPendingChord is { } pending)
        {
            firstStroke = pending.FirstStroke;
            firstStrokeLabel = firstStroke.Format(platform);
        }
        else if (TryParsePendingFirstStrokeFromHint(pendingChordHint.Peek(), platform, out var parsedFirst))
        {
            firstStroke = parsedFirst;
            firstStrokeLabel = firstStroke.Format(platform);
        }
        else
        {
            firstStrokeLabel = string.Empty;
            return Array.Empty<ChordGuideContinuationItem>();
        }

        return CollectChordContinuationsForFirstStrokeOnUi(firstStroke);
    }

    internal IReadOnlyList<ChordGuideContinuationItem> CollectChordContinuationsForFirstStrokeOnUi(KeyStroke firstStroke)
    {
        var svc = CommandService;
        svc.SyncContributions();
        var keybindings = svc.Keybindings;
        var platform = keybindings.HostPlatform;
        var context = svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);

        var snapshot = keybindings.Snapshot();
        if (snapshot.Count == 0)
            return Array.Empty<ChordGuideContinuationItem>();

        List<KeybindingRule> ordered = [with(capacity: snapshot.Count)];
        for (int i = 0; i < snapshot.Count; i++)
            ordered.Add(snapshot[i]);

        // Match KeybindingPlatform exact precedence: Source descending (User > Extension > Builtin), then DeclarationOrder descending.
        ordered.Sort(static (a, b) =>
        {
            int srcCmp = b.Source.CompareTo(a.Source);
            return srcCmp != 0 ? srcCmp : b.DeclarationOrder.CompareTo(a.DeclarationOrder);
        });

        List<KeybindingRule> activeRemovals = [];
        HashSet<KeyStroke> claimedSecondStrokes = [];
        List<ChordGuideContinuationItem> result = [with(capacity: 8)];

        for (int i = 0; i < ordered.Count; i++)
        {
            var rule = ordered[i];
            if (!rule.IsValid || !KeybindingPlatforms.Matches(rule.Platform, platform))
                continue;

            if (rule.IsRemoval)
            {
                activeRemovals.Add(rule);
                continue;
            }

            if (rule.Sequence is not { IsChord: true } seq ||
                seq.First != firstStroke ||
                seq.Second is not { } secondStroke)
            {
                continue;
            }

            if (!rule.IsUnbind && IsChordRuleSuppressedByRemovals(rule, activeRemovals))
                continue;

            var whenResult = rule.When.Evaluate(context);
            if (whenResult.HasErrors || !whenResult.IsMatch)
                continue;

            if (rule.IsUnbind)
            {
                claimedSecondStrokes.Add(secondStroke);
                continue;
            }

            if (!claimedSecondStrokes.Add(secondStroke))
                continue;

            var title = svc.Commands.TryGetDescriptor(rule.CommandId, out var desc)
                ? desc.QualifiedTitle
                : rule.CommandId;

            result.Add(new ChordGuideContinuationItem(
                CommandId: rule.CommandId,
                Title: title,
                SecondStrokeLabel: secondStroke.Format(platform),
                SecondStroke: secondStroke,
                Arguments: rule.Arguments));
        }

        if (result.Count > 1)
        {
            result.Sort(static (a, b) =>
                string.Compare(a.SecondStrokeLabel, b.SecondStrokeLabel, StringComparison.OrdinalIgnoreCase));
        }

        return result;
    }

    /// <summary>
    /// Clears the pending chord state and immediately dispatches <paramref name="item"/> via <c>DispatchUiCommand</c>.
    /// </summary>
    public void InvokeChordGuideContinuationOnUi(ChordGuideContinuationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        CommandService.Keybindings.ClearPendingChord(ChordClearReason.Completed);
        UpdatePendingChordHint(null);

        var activeTab = current.Peek();
        var capturedTarget = activeTab is not null ? CaptureTabTarget(activeTab) : null;
        string? expectedOwnerId = null;
        long? expectedOwnerGen = null;
        if (CommandService.Commands.TryGetDescriptor(item.CommandId, out var desc))
        {
            expectedOwnerId = desc.Owner.OwnerId;
            expectedOwnerGen = desc.Owner.Generation;
        }

        DispatchUiCommand(
            item.CommandId,
            CommandOrigin.Keybinding,
            capturedTarget,
            item.Arguments,
            expectedOwnerId,
            expectedOwnerGen);
    }

    /// <summary>
    /// Cancels any active pending chord and hides the Chord Shortcut Live Guide overlay.
    /// </summary>
    public void CancelChordGuideOnUi()
    {
        CommandService.Keybindings.ClearPendingChord(ChordClearReason.Escape);
        UpdatePendingChordHint(null);
    }

    private static bool TryParsePendingFirstStrokeFromHint(
        string? hint,
        KeybindingPlatformKind platform,
        out KeyStroke stroke)
    {
        stroke = default;
        if (string.IsNullOrWhiteSpace(hint))
            return false;

        int open = hint.IndexOf('(');
        int close = open >= 0 ? hint.IndexOf(')', open + 1) : -1;
        if (open < 0 || close <= open + 1)
            return false;

        var raw = hint.Substring(open + 1, close - open - 1).Trim();
        if (KeyChordSequence.TryParse(raw, platform, out var seq, out _) && !seq.IsChord)
        {
            stroke = seq.First;
            return true;
        }

        return false;
    }

    private static bool IsChordRuleSuppressedByRemovals(KeybindingRule candidate, List<KeybindingRule> activeRemovals)
    {
        if (candidate.Source == KeybindingSource.User || activeRemovals.Count == 0)
            return false;

        for (int i = 0; i < activeRemovals.Count; i++)
        {
            var removal = activeRemovals[i];
            if (!string.Equals(removal.CommandId, candidate.CommandId, StringComparison.Ordinal))
                continue;
            if (removal.Source < candidate.Source)
                continue;
            if (removal.Source == candidate.Source && removal.DeclarationOrder <= candidate.DeclarationOrder)
                continue;

            if (removal.Sequence is { } remSeq && candidate.Sequence is { } candSeq)
            {
                if (remSeq.First != candSeq.First)
                    continue;
                if (remSeq.IsChord && (!candSeq.IsChord || remSeq.Second != candSeq.Second))
                    continue;
            }

            if (!candidate.When.Implies(removal.When))
                continue;

            return true;
        }

        return false;
    }
}
