using AwA.Arc;
using AwA.Code.Core.Fonts;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Commanding;
using AwAUI.Platform;
using AwAUI.UI;
using PopoverPrimitive = AwAUI.Controls.Primitives.Popover;
using PopperAlign = AwAUI.Controls.Primitives.PopperAlign;
using PopperSide = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;
using UIButton = AwAUI.UI.Button;

namespace AwA.Code.Desktop;

/// <summary>
/// Process-wide, lazily enumerated list of installed font families. Enumeration runs once on the thread pool the
/// first time a font-family setting is shown and the result is shared by every window.
/// </summary>
internal static class InstalledFontFamilies
{
    private static readonly Lock Gate = new();
    private static Task<FontFamilyCatalog>? loadTask;
    private static Func<IReadOnlyList<string>> fontFileSource = DefaultFontFiles;

    /// <summary>The cached catalog when enumeration already finished; otherwise <see langword="null"/>.</summary>
    public static FontFamilyCatalog? TryGetCompleted()
    {
        var task = Volatile.Read(ref loadTask);
        return task is { IsCompletedSuccessfully: true } ? task.Result : null;
    }

    public static Task<FontFamilyCatalog> GetAsync()
    {
        if (Volatile.Read(ref loadTask) is { } existing)
            return existing;

        lock (Gate)
        {
            if (loadTask is null)
            {
                var source = fontFileSource;
                loadTask = Task.Run(() => Load(source));
            }
            return loadTask;
        }
    }

    /// <summary>Test hook: replaces the font file source and drops the cached catalog.</summary>
    internal static void ResetForTests(Func<IReadOnlyList<string>>? source)
    {
        lock (Gate)
        {
            fontFileSource = source ?? DefaultFontFiles;
            loadTask = null;
        }
    }

    private static FontFamilyCatalog Load(Func<IReadOnlyList<string>> source)
    {
        try
        {
            return FontFamilyCatalog.LoadFromFiles(source());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FontFamilyCatalog.Fallback;
        }
    }

    // The same directories AwAUI resolves family names against, so every listed family can actually render.
    private static IReadOnlyList<string> DefaultFontFiles() => AwAUI.Text.SystemFonts.Default.FontFiles;
}

public sealed partial class Workbench
{
    private readonly State<FontFamilyCatalog?> installedFontFamilies = new((FontFamilyCatalog?)null);
    private int installedFontFamiliesRequested;

    /// <summary>Reactive installed-font catalog; <see langword="null"/> until the background enumeration completes.</summary>
    internal FontFamilyCatalog? InstalledFontFamiliesOnUi => installedFontFamilies.Value;

    /// <summary>Non-tracking read of <see cref="InstalledFontFamiliesOnUi"/> for event handlers.</summary>
    internal FontFamilyCatalog? PeekInstalledFontFamiliesOnUi() => installedFontFamilies.Peek();

    /// <summary>Starts (once per window) the shared background font enumeration and publishes the result to the UI.</summary>
    internal void EnsureInstalledFontFamiliesRequestedOnUi()
    {
        if (Interlocked.Exchange(ref installedFontFamiliesRequested, 1) != 0)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "settings.font_families.enumerate",
            async ct =>
            {
                var catalog = await InstalledFontFamilies.GetAsync().WaitAsync(ct).ConfigureAwait(false);
                Post(() => installedFontFamilies.Value = catalog);
            },
            epoch: WindowEpoch);
    }
}

/// <summary>
/// String setting editor for comma-separated font family stacks. The text field keeps free-form editing of the full
/// fallback stack (draft-buffered like <see cref="SettingsStringInput"/>); the adjacent list button opens a searchable
/// list of installed families (monospaced first) plus well-known coding fonts. Picking a family replaces the primary
/// (first) family and keeps the rest of the stack.
/// </summary>
internal sealed class SettingsFontFamilyInput(
    Workbench owner,
    string settingKey,
    string title,
    string committedValue,
    string? placeholder,
    SettingsScope scope,
    bool disabled) : Component
{
    /// <summary>Rows rendered at once; typing narrows the list further.</summary>
    internal const int MaxVisibleRows = 200;

    private const int PageStep = 8;
    private const string PreviewSample = "AaBbCc 0O 1lI {}[] => != ;";

    private Workbench owner = owner;
    private string settingKey = settingKey;
    private string title = title;
    private string committedValue = committedValue;
    private string? placeholder = placeholder;
    private SettingsScope scope = scope;
    private bool disabled = disabled;

    private readonly State<string?> draft = new((string?)null);
    private readonly State<bool> open = new(false);
    private readonly State<string> query = new("");
    private readonly State<int> activeIndex = new(0);
    private readonly Ref<Element> searchRef = new();
    private readonly Ref<Element> listRef = new();
    private readonly List<Ref<Element>> rowRefs = [];
    private List<FontFamilyEntry> visibleRows = [];

    protected override bool CanAdoptProps(Component other) =>
        other is SettingsFontFamilyInput s &&
        ReferenceEquals(owner, s.owner) &&
        string.Equals(settingKey, s.settingKey, StringComparison.Ordinal) &&
        scope == s.scope;

    // Constructor-supplied props are invisible to the generated PropsEqual, so compare them explicitly; otherwise the
    // reconciler would skip this subtree and keep showing a stale value after the setting changes elsewhere.
    protected override bool PropsEqual(Component other) =>
        other is SettingsFontFamilyInput s &&
        string.Equals(committedValue, s.committedValue, StringComparison.Ordinal) &&
        string.Equals(title, s.title, StringComparison.Ordinal) &&
        string.Equals(placeholder, s.placeholder, StringComparison.Ordinal) &&
        disabled == s.disabled;

    protected override void AdoptProps(Component other)
    {
        var s = (SettingsFontFamilyInput)other;
        if (!string.Equals(committedValue, s.committedValue, StringComparison.Ordinal))
            draft.Value = null;
        owner = s.owner;
        title = s.title;
        committedValue = s.committedValue;
        placeholder = s.placeholder;
        scope = s.scope;
        disabled = s.disabled;
    }

    protected override void OnMount() => owner.EnsureInstalledFontFamiliesRequestedOnUi();

    private string CurrentText => draft.Peek() ?? committedValue;

    private void Commit(string candidate)
    {
        draft.Value = null;
        if (disabled || string.Equals(candidate, committedValue, StringComparison.Ordinal))
            return;
        owner.TriggerUpdateSettingFromUi(settingKey, AotJson.Element(candidate), scope);
    }

    private void Pick(FontFamilyEntry entry)
    {
        var next = FontFamilyStack.ApplyPick(CurrentText, entry.Name);
        SetOpen(false);
        if (disabled || string.Equals(next, committedValue, StringComparison.Ordinal))
        {
            draft.Value = null;
            return;
        }

        // Keep the picked stack visible until the settings write round-trips (AdoptProps clears the draft).
        draft.Value = next;
        owner.TriggerUpdateSettingFromUi(settingKey, AotJson.Element(next), scope);
    }

    private void SetOpen(bool next)
    {
        if (next && disabled)
            return;
        if (next == open.Peek())
            return;

        if (next)
        {
            query.Value = "";
            var catalog = owner.PeekInstalledFontFamiliesOnUi() ?? FontFamilyCatalog.Fallback;
            var rows = catalog.Filter(null, MaxVisibleRows, out _);
            activeIndex.Value = Math.Max(0, IndexOfFamily(rows, FontFamilyStack.GetPrimaryFamily(CurrentText)));
        }
        open.Value = next;
    }

    private static int IndexOfFamily(List<FontFamilyEntry> rows, string? family)
    {
        if (family is null)
            return -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].Name, family, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private void MoveActive(int delta, bool wrap)
    {
        int count = visibleRows.Count;
        if (count == 0)
            return;
        int current = Math.Clamp(activeIndex.Peek(), 0, count - 1);
        int next = current + delta;
        next = wrap ? ((next % count) + count) % count : Math.Clamp(next, 0, count - 1);
        activeIndex.Value = next;
    }

    private void ScrollActiveIntoView()
    {
        if (!IsMounted || !open.Peek())
            return;
        int index = activeIndex.Peek();
        if ((uint)index < (uint)rowRefs.Count && index < visibleRows.Count &&
            rowRefs[index].Current is { } row && listRef.Current is { } list)
        {
            _ = list.ScrollController.ScrollIntoView(row);
        }
    }

    private void OnTextKeyDownCapture(KeyEvent e)
    {
        // Alt+Down opens the list from the text field, like a native combo box.
        if (e.PhysicalKey == PhysicalKey.ArrowDown && e.Modifiers.HasFlag(KeyModifiers.Alt) && !disabled)
        {
            e.PreventDefault();
            e.StopPropagation();
            SetOpen(true);
        }
    }

    private void OnListKeyDownCapture(KeyEvent e)
    {
        if (DesktopKeyMapper.IsImeOrDeadKey(e) || (searchRef.Current is InputElement { IsComposing: true }))
            return;

        switch (e.PhysicalKey)
        {
            case PhysicalKey.ArrowDown:
                MoveActive(+1, wrap: true);
                break;
            case PhysicalKey.ArrowUp:
                MoveActive(-1, wrap: true);
                break;
            case PhysicalKey.PageDown:
                MoveActive(+PageStep, wrap: false);
                break;
            case PhysicalKey.PageUp:
                MoveActive(-PageStep, wrap: false);
                break;
            case PhysicalKey.Home when e.Modifiers.HasFlag(KeyModifiers.Control) || e.Modifiers.HasFlag(KeyModifiers.Meta):
                MoveActive(-visibleRows.Count, wrap: false);
                break;
            case PhysicalKey.End when e.Modifiers.HasFlag(KeyModifiers.Control) || e.Modifiers.HasFlag(KeyModifiers.Meta):
                MoveActive(+visibleRows.Count, wrap: false);
                break;
            case PhysicalKey.Enter or PhysicalKey.NumpadEnter:
            {
                int index = activeIndex.Peek();
                if ((uint)index < (uint)visibleRows.Count)
                    Pick(visibleRows[index]);
                break;
            }
            case PhysicalKey.Escape:
                SetOpen(false);
                break;
            default:
                return;
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    protected override Node Build()
    {
        var displayed = draft.Value ?? committedValue;
        bool isOpen = open.Value && !disabled;
        var loadedCatalog = owner.InstalledFontFamiliesOnUi;
        var catalog = loadedCatalog ?? FontFamilyCatalog.Fallback;
        var primary = FontFamilyStack.GetPrimaryFamily(displayed);

        UseEffect(() =>
        {
            if (isOpen)
                Root?.RequestAfterLayout(ScrollActiveIntoView);
            return null;
        }, isOpen, activeIndex.Value, query.Value);

        var textInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = displayed,
            Placeholder = placeholder,
            Disabled = disabled,
            ValueChanged = next => draft.Value = next,
            OnChange = e => Commit(e.Value),
            OnSubmit = e => Commit(e.Value),
            Rest = new AttributeDictionary
            {
                ["data-setting-key"] = settingKey,
                ["data-slot"] = "settings-font-family-input",
                ["aria-label"] = $"{title} ({settingKey})",
            },
        };

        var browseLabel = owner.L("settings.fontPicker.browse", title);
        var browseButton = new UIButton
        {
            Class = "wb-button wb-font-picker-trigger",
            Disabled = disabled,
            Children = [Workbench.Glyph(ArcIcons.ChevronsUpDown, 13)],
        };
        browseButton.Attributes["type"] = "button";
        browseButton.Attributes["title"] = browseLabel;
        browseButton.Attributes["aria-label"] = browseLabel;
        browseButton.Attributes["aria-haspopup"] = "listbox";
        browseButton.Attributes["data-slot"] = "settings-font-picker-trigger";
        browseButton.Attributes["data-setting-key"] = settingKey;
        browseButton.OnKeyDown = e =>
        {
            if (!isOpen && e.PhysicalKey is PhysicalKey.ArrowDown or PhysicalKey.ArrowUp)
            {
                e.PreventDefault();
                SetOpen(true);
            }
        };

        var row = new Div
        {
            Class = "wb-font-picker-field",
            OnKeyDownCapture = OnTextKeyDownCapture,
            Children =
            [
                new Div { Style = "flex:1;min-width:0;overflow:hidden;border-radius:var(--arc-radius-control, 6px);", Children = [textInput] },
                new PopoverPrimitive.Trigger { AsChild = true, Children = [browseButton] },
            ],
        };

        return new PopoverPrimitive.Root
        {
            Open = isOpen,
            OnOpenChange = SetOpen,
            Children =
            [
                new PopoverPrimitive.Anchor { AsChild = true, Children = [row] },
                new PopoverPrimitive.Portal
                {
                    Children =
                    [
                        new PopoverPrimitive.Content
                        {
                            Side = PopperSide.Bottom,
                            SideOffset = 4,
                            Align = PopperAlign.Start,
                            CollisionPadding = 8,
                            Class = "wb-font-picker",
                            Attributes = new AttributeDictionary
                            {
                                ["data-slot"] = "settings-font-picker",
                                ["data-setting-key"] = settingKey,
                                ["aria-label"] = browseLabel,
                            },
                            OnOpenAutoFocus = e =>
                            {
                                e.PreventDefault();
                                searchRef.Current?.Focus();
                            },
                            Children = isOpen ? BuildPopup(catalog, loadedCatalog is null, displayed, primary) : [],
                        },
                    ],
                },
            ],
        };
    }

    private NodeList BuildPopup(FontFamilyCatalog catalog, bool loading, string displayed, string? primary)
    {
        var rows = catalog.Filter(query.Value, MaxVisibleRows, out int totalMatches);
        visibleRows = rows;
        int active = rows.Count == 0 ? -1 : Math.Clamp(activeIndex.Value, 0, rows.Count - 1);
        while (rowRefs.Count < rows.Count)
            rowRefs.Add(new Ref<Element>());

        var search = new AwA.Arc.Input
        {
            Ref = searchRef,
            Size = ControlSize.Small,
            Value = query.Value,
            Placeholder = owner.L("settings.fontPicker.filter"),
            Leading = Workbench.Glyph(ArcIcons.Search, 13),
            ValueChanged = next =>
            {
                query.Value = next;
                activeIndex.Value = 0;
            },
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "settings-font-picker-filter",
                ["aria-label"] = owner.L("settings.fontPicker.filter"),
            },
        };

        var list = new Div { Ref = listRef, Class = "wb-font-picker-list" };
        list.Attributes["role"] = "listbox";
        list.Attributes["data-slot"] = "settings-font-picker-list";
        list.Attributes["aria-label"] = owner.L("settings.fontPicker.title");

        if (rows.Count == 0)
        {
            var empty = new Text(owner.L("settings.fontPicker.noMatch", query.Value.Trim())) { Class = "wb-font-picker-empty" };
            empty.Attributes["data-slot"] = "settings-font-picker-empty";
            list.Children.Add(empty);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            var entry = rows[i];
            int index = i;
            bool isPrimary = primary is not null && string.Equals(entry.Name, primary, StringComparison.OrdinalIgnoreCase);
            bool inStack = !isPrimary && FontFamilyStack.Contains(displayed, entry.Name);

            var item = new UIButton
            {
                Ref = rowRefs[i],
                Class = index == active ? "wb-font-picker-row wb-font-picker-row-active" : "wb-font-picker-row",
                OnPointerEnter = _ =>
                {
                    if (activeIndex.Peek() != index)
                        activeIndex.Value = index;
                },
                OnClick = _ => Pick(entry),
                Children =
                [
                    isPrimary
                        ? Workbench.Glyph(ArcIcons.Check, 13)
                        : new Div { Style = "width:13px;height:13px;flex-shrink:0;" },
                    new Text(entry.Name) { Class = "wb-font-picker-name wb-truncate" },
                ],
            };
            if (BadgeFor(entry, inStack) is { } badge)
                item.Children.Add(new Text(badge) { Class = "wb-font-picker-badge" });

            item.Attributes["type"] = "button";
            item.Attributes["role"] = "option";
            item.Attributes["tabindex"] = "-1";
            item.Attributes["aria-selected"] = isPrimary ? "true" : "false";
            item.Attributes["data-slot"] = "settings-font-picker-item";
            item.Attributes["data-font-family"] = entry.Name;
            item.Attributes["data-active"] = index == active ? "true" : "false";
            item.Attributes["data-monospace"] = entry.IsMonospace ? "true" : "false";
            item.Attributes["data-origin"] = entry.Origin switch
            {
                FontFamilyOrigin.Installed => "installed",
                FontFamilyOrigin.Generic => "generic",
                FontFamilyOrigin.NotInstalled => "not-installed",
                _ => "installed",
            };
            list.Children.Add(item);
        }

        var footer = new Div { Class = "wb-font-picker-footer" };
        footer.Attributes["data-slot"] = "settings-font-picker-footer";
        if (active >= 0 && rows[active].Origin != FontFamilyOrigin.NotInstalled)
        {
            // Only the highlighted family is previewed, so browsing never loads every installed font at once.
            var preview = new Text(PreviewSample)
            {
                Class = "wb-font-picker-preview wb-truncate",
                Style = $"font-family:{FontFamilyStack.Format(rows[active].Name)}, {FontFamilyStack.GenericMonospace};",
            };
            preview.Attributes["data-slot"] = "settings-font-picker-preview";
            preview.Attributes["aria-hidden"] = "true";
            footer.Children.Add(preview);
        }
        else
        {
            footer.Children.Add(new Div { Class = "wb-fill" });
        }

        string status = loading
            ? owner.L("settings.fontPicker.loading")
            : totalMatches > rows.Count
                ? owner.L("settings.fontPicker.truncated", rows.Count, totalMatches)
                : query.Value.Trim().Length > 0
                    ? owner.L("settings.fontPicker.matches", totalMatches)
                    : owner.L("settings.fontPicker.count", catalog.InstalledFamilyCount);
        var statusText = new Text(status) { Class = "wb-font-picker-status" };
        statusText.Attributes["data-slot"] = "settings-font-picker-status";
        statusText.Attributes["aria-live"] = "polite";
        footer.Children.Add(statusText);

        return
        [
            new Div
            {
                Class = "wb-font-picker-panel",
                OnKeyDownCapture = OnListKeyDownCapture,
                Children = [new Div { Class = "wb-font-picker-search", Children = [search] }, list, footer],
            },
        ];
    }

    private string? BadgeFor(FontFamilyEntry entry, bool inStack) => entry.Origin switch
    {
        FontFamilyOrigin.Generic => owner.L("settings.fontPicker.generic"),
        FontFamilyOrigin.NotInstalled => owner.L("settings.fontPicker.notInstalled"),
        _ when inStack => owner.L("settings.fontPicker.fallback"),
        _ => entry.IsMonospace ? owner.L("settings.fontPicker.monospace") : null,
    };
}
