# Changelog

All notable changes to **AwA Code** (`AwAUI/AwA.Code`) are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [v0.1.25] - 2026-12-31

### Added

- **Extension Host `MainThreadSecretState` RPC and persistent secret storage ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Implemented `MainThreadSecretState` (`$getPassword`, `$setPassword`, `$deletePassword`, `$getKeys`, and `$onDidChangePassword` notifications) in the Code OSS Extension Host bridge with atomic `0o600` persistence to `host-data/secret-storage.json`, unblocking extensions that rely on `context.secrets` (such as Git/AI commit extensions). Also restored persisted `memento-storage.json` entries on host startup.
- **Full `MainThreadLanguageFeatures` provider bridging for third-party extensions ([#87](https://github.com/AwAUI/AwA.Code/issues/87)):** Upgraded `references`, `typeDefinition`, `implementation`, `declaration`, `documentSymbols` (with 0-based Code OSS to 1-based LSP `SymbolKind` mapping), `signatureHelp`, and `rename` (`prepareRename` + `provideRenameEdits`) from stubs to full end-to-end RPC implementations wired into the workbench `LSP -> Extension` fallback chain, enabling standard `vscode-languageclient` extensions to drive Outline, Go to Symbol, Find References, navigation, parameter hints, and F2 Rename natively.
- **Live TextMate grammar & language configuration registration in `AwA.Arc` ([#87](https://github.com/AwAUI/AwA.Code/issues/87)):** Wired `ExtensionLanguageAndGrammarSynchronizer` directly into `AwA.Arc.CodeEditorLanguages` (`RegisterLanguage` with `language-configuration.json` and `RegisterTextMateGrammar` supporting `.tmLanguage.json`, XML Plist `.tmLanguage`, `injectTo`, and `embeddedLanguages`), with clean revocation on disable/untrust/uninstall/teardown, pre-parse syntax validation, and structured load diagnostics in the **Extension Host** output channel.
- **Extension semantic tokens wired into `CodeEditor` rendering ([#87](https://github.com/AwAUI/AwA.Code/issues/87)):** Connected `QueryExtensionDocumentSemanticTokensAsync` and `contributes.semanticTokenTypes.superType` resolution to `EditorDocument.RegisterSemanticTokensProvider`, dynamically binding per-document providers and refreshing on `$emitDocumentSemanticTokensEvent`.
- **Unified eager activation for trusted Node extensions ([#87](https://github.com/AwAUI/AwA.Code/issues/87)):** Added `activateByEvent` RPC support and aligned Node extension startup activation with the native host model so trusted enabled Node extensions declaring `*`, `onStartupFinished`, matching `onLanguage:*`, or `workspaceContains:*` activate automatically with activation reasons logged to the **Extension Host** output channel.
- **Draggable vertical splitters and persistent heights in the Explorer sidebar ([#86](https://github.com/AwAUI/AwA.Code/issues/86)):** Added 4px vertical resize sashes for expanded **Open Editors**, **Outline**, **Timeline**, and Explorer extension view sections, removed the fixed 240px max-height cap, supported double-click reset to auto height, and persisted section heights in workspace chrome recovery.

### Changed

- **AwAUI 0.3.32 & AwAUI.Arc 0.3.11:** Upgraded `AwAUI.Desktop.App` and `AwAUI.WebView.Desktop` to `0.3.32`, upgraded all `AwAUI.Arc.*` packages to `0.3.11`, and updated desktop components to source-generated `partial` components with `PropsEqual` optimizations.
- **Hover-revealed inline row actions in Source Control ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Wrapped per-file and per-folder Stage, Unstage, Discard, History, and Open File actions inside `.wb-scm-row-actions`, hiding them when idle so file names use the full sidebar width and revealing them on row hover, keyboard focus, or selection.
- **Persistent Source Control Tree/List view mode ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Persisted the Source Control **View as Tree / View as List** toggle in workspace chrome recovery across restarts, with `scm.defaultViewMode` as fallback when not explicitly set.

### Fixed

- **`editor.formatOnSave` bypassing extension formatters ([#87](https://github.com/AwAUI/AwA.Code/issues/87)):** Removed the native-LSP-only gate in `FormatTabBeforeSaveIfEnabledAsync` so save-time formatting follows the unified `LSP -> Extension DocumentFormattingEditProvider -> LocalDocumentFormatter` pipeline even when no native LSP server is active.
- **Terminal find navigation direction with `AwAUI.Arc.Terminal 0.3.11`:** Aligned `NavigateSearchMatchOnUi` with `ManagedVtBackend.NextMatch()` / `PreviousMatch()` in `AwAUI.Arc.Terminal 0.3.11` so Previous (`↑`) and Next (`↓`) navigate in the expected direction.

## [v0.1.24] - 2026-12-29

### Changed

- **Source Control discard confirmation modal ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Upgraded working-tree discard and untracked file deletion confirmations from an inline sidebar strip to a centered modal dialog consistent with workbench confirmation prompts, with focus-restoration guards while open.
- **Run & Debug launch configuration dropdown search ([#81](https://github.com/AwAUI/AwA.Code/issues/81)):** Always show the configuration search input in the Run & Debug dropdown whenever at least one launch or compound configuration exists.

### Fixed

- **Source Control commit confirmation banner persisting in sidebar ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Routed Git commit success feedback (`scmOp.commitSucceeded`) to auto-dismissing bottom-right toast notifications instead of leaving a permanent inline `Info` banner in the Source Control sidebar.
- **Empty terminal panel state on workspace recovery, top menu open, and Zen Mode exit ([#84](https://github.com/AwAUI/AwA.Code/issues/84)):** Collapsed the bottom panel on workspace chrome restore when it would otherwise reopen onto an empty Terminal tab with zero sessions (preserving the saved Terminal tab and height so toggling the panel immediately spawns a shell), and ensured opening the Terminal tab via the top menu or exiting Zen Mode auto-creates a default terminal session.

## [v0.1.23] - 2026-12-27

### Added

- **Source Control commit split dropdown & quick actions ([#80](https://github.com/AwAUI/AwA.Code/issues/80)):** Added a split dropdown menu beside the primary Commit button exposing **Commit**, **Commit & Push**, **Commit & Sync**, **Amend Last Commit**, **Sync Changes**, **Pull**, **Push**, and **Undo Last Commit**.
- **Searchable Run & Debug launch configuration dropdown ([#81](https://github.com/AwAUI/AwA.Code/issues/81)):** Upgraded the launch configuration selector to a popover dropdown that auto-refreshes `.vscode/launch.json` on open, supports filtering configurations and compounds, and includes **Add Configuration…** and **Open launch.json** actions directly in the menu.
- **Terminal split-group tree indicators & grouped new-terminal controls ([#84](https://github.com/AwAUI/AwA.Code/issues/84)):** Grouped the **New Terminal (`+`)** and **Profile Picker (`⌄`)** header buttons together, and rendered VS Code-style tree connectors (`┌` / `├` / `└`) with inline split/close actions in the terminal session list to clearly visualize split relationships.
- **Extension `editor/title/run`, `view/title`, and custom grammar/semantic token contributions ([#79](https://github.com/AwAUI/AwA.Code/issues/79)):** Added end-to-end support for extension `contributes.languages` / `grammars` / `semanticTokenTypes`, `DocumentSemanticTokensProvider` bridging across Extension Host and Desktop, `editor/title/run` buttons and split menus, `view/title` navigation actions, theme-aware package command icons (`IconLight`/`IconDark`), and `WhenExpression` regex (`=~`) and membership (`in` / `not in`) operators.

### Changed

- **Testing sidebar header alignment ([#82](https://github.com/AwAUI/AwA.Code/issues/82)):** Moved Refresh, Run All, Run Failed, Multi-Select, and Stop actions onto the Testing sidebar heading row to eliminate wasted vertical space and align with Explorer, Source Control, and Run & Debug views.
- **Streamlined Run & Debug and Source Control sidebars ([#80](https://github.com/AwAUI/AwA.Code/issues/80), [#81](https://github.com/AwAUI/AwA.Code/issues/81)):** Removed duplicate refresh buttons and heavy card framing in Run & Debug, combined the Source Control branch pill and quick actions into a single balanced header row, hid the empty **Unsaved Changes (0)** section in active Git repositories, and routed transient Git `Info` feedback to auto-dismissing bottom-right toast notifications while centering inline warning/error banner baselines.

### Fixed

- **Missing localization for untitled buffer hints, tabstrip, and walkthroughs ([#85](https://github.com/AwAUI/AwA.Code/issues/85)):** Added missing `"untitled"`, `"tabstrip"`, and `"walkthrough"` prefix routes to `WorkbenchCatalog.TryLookupEntry` so untitled editor hints (`untitled.hintPrefix` / `untitled.selectLanguage` / `untitled.hintSuffix`) and 55 onboarding/walkthrough strings resolve cleanly in English and Simplified Chinese.
- **Windows custom titlebar caption button height ([#83](https://github.com/AwAUI/AwA.Code/issues/83)):** Stretched the Windows titlebar right container and `.wb-win-controls` to full titlebar height (`100%`, `46px` wide) so minimize, maximize, and close buttons sit flush with the top and bottom edges.
- **Terminal split ordering, empty-panel reopen state, selection drag capture, and Windows installer launch mitigation ([#84](https://github.com/AwAUI/AwA.Code/issues/84)):** Inserted split panes adjacent to their source terminal in both the session list and split groups, auto-created a default terminal when reopening the bottom panel onto the Terminal tab via `ToggleBottomPanel()` / `ToggleBottomPanelTab()`, captured left-button pointer drag on terminal viewports so releasing outside the terminal cleanly ends selection, and added `shellexec` to the Windows Inno Setup `[Run]` entry to avoid inheriting `ProcessRedirectionTrustPolicy` (`ERROR_UNTRUSTED_MOUNT_POINT`) when launching after install.
- **Inlay hint settings and C# Roslyn configuration synchronization ([#77](https://github.com/AwAUI/AwA.Code/issues/77)):** Registered built-in `editor.inlayHints.enabled`, preserved dynamic sub-namespace setting titles, harmonized all six `awacode.csharp.inlayHints.*` keys to Roslyn, and pushed live `workspace/didChangeConfiguration` updates.

## [v0.1.22] - 2026-12-25

### Added

- **Automatic workspace session & layout recovery ([#78](https://github.com/AwAUI/AwA.Code/issues/78)):** Wired `Workbench.Recovery` persistence and restoration across the full workbench lifecycle (debounced layout saves, teardown flush, outgoing save on workspace switch / close folder, and automatic restore on reopen) to preserve open editor tabs, split layout, active tab, cursor/scroll state, and Hot Exit drafts while safely skipping deleted files.
- **Windowed viewer for large text files over 32 MiB ([#75](https://github.com/AwAUI/AwA.Code/issues/75)):** Added `LargeFileWindowReader` and a bounded read-only windowed editor mode with chunk navigation (previous/next/start/end/jump) so multi-hundred-megabyte text files (such as `.jsonl` and `.log`) open smoothly with bounded memory usage.
- **Commit diff line stats in Git History Graph ([#73](https://github.com/AwAUI/AwA.Code/issues/73)):** Added theme-aware green/red insertion and deletion line counts to the Git Commit History Graph details inspector and aligned color-coded `+N / -M` counts in the Source Control Recent Commits hover card.

### Changed

- **AwAUI 0.3.16 & AwAUI.Arc 0.3.7:** Upgraded `AwAUI.Desktop.App` and `AwAUI.WebView.Desktop` to `0.3.16`, and upgraded all `AwAUI.Arc.*` packages to `0.3.7`.
- **Testing pane selection UX and Dark Mode contrast ([#74](https://github.com/AwAUI/AwA.Code/issues/74)):** Unified the test row leading status/checkbox slot so checkboxes appear on hover or in multi-select mode without sitting beside hollow status circles, added a toolbar multi-select toggle, and improved unchecked checkbox border contrast in Dark Mode.

### Fixed

- **Diff overview ruler marker positioning and click navigation ([#72](https://github.com/AwAUI/AwA.Code/issues/72)):** Projected `DiffOverviewRuler` markers in editor scroll space (accounting for short files, side-by-side alignment view zones, inline deleted rows, and collapsed unchanged regions) and fixed click hit-testing and direct line navigation.
- **Source Control Recent Commits hover card jitter and bottom clipping ([#71](https://github.com/AwAUI/AwA.Code/issues/71)):** Isolated hover diff-stat updates into a dedicated `RecentCommitHoverStatsView` component with reserved row height to prevent double full-view rebuilds and popper jitter, and removed nested `overflow-y: auto` clipping on commit descriptions.
- **Windows 11 integrated terminal double characters and `Shift` leaking `@` ([#76](https://github.com/AwAUI/AwA.Code/issues/76)):** Intercepted bare modifier keys (`VK_LSHIFT`/`VK_RSHIFT`, etc.) before PTY delivery and added `TerminalInputGuard` to deduplicate Win32 Input Mode (`?9001h`) CSI sequences against `WM_CHAR` / IME commits without affecting CJK, full-width input, or rapid repeated keys.
- **False-positive "99+ references" CodeLens on C# switch arms ([#64](https://github.com/AwAUI/AwA.Code/issues/64)):** Replaced loose token scanning in `WorkspaceReferenceCodeLensAnalyzer` with zero-allocation `ReadOnlySpan<char>` C# declaration header parsing, eliminating false positives on switch expression arms (`_ => throw new ...`), object creations, lambdas, and control statements.
- **Misleading binary-file notice for oversize text files ([#75](https://github.com/AwAUI/AwA.Code/issues/75)):** Ensured oversize files probe for binary content first and display accurate oversize/large-file messaging instead of reporting text files as binary.

## [v0.1.21] - 2026-12-24

### Added

- **Editor context menu: Copy Path with Line Range ([#60](https://github.com/AwAUI/AwA.Code/issues/60)):** Added `editor.action.copyPathWithLineRange` to the editor context menu, copying the file path together with the selected line range (single-line and multi-line selections).
- **Diff overview ruler with change markers ([#61](https://github.com/AwAUI/AwA.Code/issues/61)):** Added `DiffOverviewRuler`, rendering added, modified, and deleted change markers beside the diff scrollbar in Source Control diffs, with a new `diffEditor.overviewRulerWidth` setting (default 14px, range 10-36).
- **Resizable Git history commit details panel ([#62](https://github.com/AwAUI/AwA.Code/issues/62)):** The commit inspector in the history graph now has a taller default height (320px) and a draggable sash (160-720px).
- **Testing: multi-select batch execution and wider Test Explorer ([#63](https://github.com/AwAUI/AwA.Code/issues/63)):** Test nodes can be multi-selected and run together via a **Run Selected (N)** toolbar action, and the primary sidebar can now be resized up to 760px.
- **Welcome page as an editor tab ([#67](https://github.com/AwAUI/AwA.Code/issues/67)):** Reworked the Welcome view (`Workbench.Welcome`) to open as a regular editor tab or in an empty editor group, aligned with the top-tab **New Untitled File** flow, with localized onboarding strings.
- **Dynamic multi-root workspaces:** Added `MultiRootFoldersConfigurationTarget` and synchronized adding and removing workspace folders across Configuration (per-folder settings, preserving `.code-workspace` settings), Workspace Trust (fail-closed when adding an untrusted folder; trust all roots together), the Extension Host (`updateWorkspaceFolders` bridge and `onDidChangeWorkspaceFolders`), Language Services, Explorer file operations across roots, and Testing/Tasks discovery across all mounted roots.
- **Roslyn workspace loader for C#:** Added `RoslynWorkspaceLoader` to discover and open `.slnx`/`.sln` solutions and standalone `.csproj` projects (`solution/open` / `project/open`) for the C# language server, with frame-atomic JSON-RPC notification injection.
- **Linux system clipboard:** Added `LinuxSystemClipboard`, routing copy/paste through the native system clipboard transport with newline normalization.
- **macOS Liquid Glass app icon:** Added the `AppIcon.icon` source and compiled `Assets.car`, and `package-release.mjs` now writes `CFBundleIconName` and bundles `Assets.car` in the `.app`.

### Changed

- **CI/release workflow actions:** Upgraded `actions/checkout` to v7, `setup-dotnet` to v6, `setup-node` to v7, `cache` to v6, `upload-artifact` to v7, and `download-artifact` to v8.

### Fixed

- **Incorrect "99+ references" CodeLens ([#64](https://github.com/AwAUI/AwA.Code/issues/64)):** Async methods and static lambdas are no longer treated as method declarations by the reference CodeLens provider.
- **Search result click does not open the file ([#65](https://github.com/AwAUI/AwA.Code/issues/65)):** Clicking a search result now opens the file and jumps to the matching location.
- **C# Go to Definition for types in other files ([#66](https://github.com/AwAUI/AwA.Code/issues/66)):** Fixed symbol resolution for classes declared as partial across different files, restoring **Go to Definition**.
- **Duplicate characters in the integrated terminal on Windows ([#68](https://github.com/AwAUI/AwA.Code/issues/68)):** The terminal IME bridge now deduplicates the `WM_CHAR` / `insertText` echo while preserving repeated key presses and CJK composition.
- **White border around the macOS app icon at large sizes ([#69](https://github.com/AwAUI/AwA.Code/issues/69)):** Shipped the Liquid Glass `Assets.car` icon so large Dock and Finder icons render without a white frame.
- **Copy and paste unavailable on Linux ([#70](https://github.com/AwAUI/AwA.Code/issues/70)):** Copy and paste now use the Linux system clipboard.

## [v0.1.20] - 2026-12-23

### Added

- **Close Folder command & menu item ([#46](https://github.com/AwAUI/AwA.Code/issues/46)):** Added `workbench.action.closeFolder` (default chord `primary+k f`), localized **File -> Close Folder**, and `Workbench.CloseFolderAsync` with unsaved-document confirmation to return cleanly to an Empty Workspace / Welcome window without spurious trust prompts.
- **Middle-click to close editor tabs & persistent image preview fit-to-window ([#44](https://github.com/AwAUI/AwA.Code/issues/44)):** Middle-clicking an editor tab closes it with full reopen-history and dirty-save guards. Image previews now default to **Fit to Window** and persist the preference via `workbench.imagePreview.defaultFitToWindow`.
- **Incremental infinite-scroll loading for Recent Commits ([#50](https://github.com/AwAUI/AwA.Code/issues/50)):** Added `skip` pagination in `GitRepositoryService.GetRecentCommitsAsync`, scroll-triggered lazy loading with a fallback **Load More Commits** button, reentrancy guards, and stale-response cancellation in Source Control.
- **Multi-line auto-resizing commit message input ([#52](https://github.com/AwAUI/AwA.Code/issues/52)):** Replaced the single-line commit box with an auto-resizing multi-line `TextArea` (supporting soft wrapping and CJK column widths) capped at a max height with vertical scrolling; `Enter` inserts a newline and `Ctrl/Cmd+Enter` commits.
- **Full commit messages in Git history graph ([#56](https://github.com/AwAUI/AwA.Code/issues/56)):** Parsed full commit bodies (`%b`) with NUL record framing in `GitRepositoryService.GetCommitGraphAsync` and `GitGraphLayoutEngine` (backward-compatible with legacy `0x1E` / 8-field records), included body text in graph search matching, removed subject truncation, and added a scrollable commit body panel in `GitGraphView`.

### Changed

- **AwAUI 0.3.8 & AwAUI.Arc 0.3.4:** Upgraded `AwAUI.Desktop.App` and `AwAUI.WebView.Desktop` to `0.3.8`, and upgraded all `AwAUI.Arc.*` packages to `0.3.4`.
- **Notification auto-dismiss & noise filtering ([#49](https://github.com/AwAUI/AwA.Code/issues/49)):** Added hover-pausable auto-dismiss timers for transient notifications (Info 4.5s, Warning 7s) while keeping errors and actionable notices persistent, cleaning up timers on dispose, and silencing routine clipboard/compare/revert toasts.
- **Open newly added files directly in Source Control ([#51](https://github.com/AwAUI/AwA.Code/issues/51)):** Clicking untracked or newly staged-added files in Source Control opens them directly in a regular editor instead of an empty side-by-side diff; modified, deleted, renamed, and unmerged entries continue opening diff views.
- **Direct UI-thread native file/folder picker launch ([#59](https://github.com/AwAUI/AwA.Code/issues/59)):** Started OS open/save pickers directly on the UI thread in `Workbench.Pick` and `Workbench.MultiRootWorkspace` (with `CheckAccess()` marshaling guards), removing redundant `ThreadPool -> UI` round-trips before showing native dialogs such as macOS `NSOpenPanel`.

### Fixed

- **Untitled file Save / Save As crash on macOS ([#54](https://github.com/AwAUI/AwA.Code/issues/54)):** Marshaled all `Platform.Files` save/open file and folder dialogs onto the UI thread (`SaveFileDialogOnUiAsync`, `OpenFileDialogOnUiAsync`, `OpenFolderDialogOnUiAsync`) to prevent off-UI-thread AppKit crashes when saving untitled files or opening workspace dialogs.
- **Secondary-instance new window & Jump List activation failures ([#45](https://github.com/AwAUI/AwA.Code/issues/45), [#48](https://github.com/AwAUI/AwA.Code/issues/48), [#46](https://github.com/AwAUI/AwA.Code/issues/46)):** Captured the UI `IDispatcher` in `Program.cs` and `MultiWindowCoordinator` (setting `Reactive.DefaultDispatcher` and failing explicitly if detached) so secondary-instance launches, CLI activations, and Windows taskbar Jump List clicks marshal window spawning and focus onto the UI thread instead of throwing `InvalidOperationException`. Included sanitized exception messages and inner exceptions in `activation.*_failed` diagnostics.
- **Windows 10 extra native border in custom chrome ([#53](https://github.com/AwAUI/AwA.Code/issues/53)):** Restricted `WindowDecorations.ExtendClientArea` (and the borderless `.wb-frame-extended` CSS class) to Windows 11 (build >= 22000), falling back to `WindowDecorations.None` on Windows 10 to eliminate stacked DWM borders and duplicate window buttons.
- **Live Markdown editor multi-line & CJK clipping ([#42](https://github.com/AwAUI/AwA.Code/issues/42)):** Updated inline Markdown editor height estimation to account for soft wrapping and double-width CJK characters (capped at 640px with `overflow-y:auto`) and prevented the outer wrapper from clipping expanded text areas.
- **Source Control expand/collapse lag on large change lists ([#47](https://github.com/AwAUI/AwA.Code/issues/47)):** Built zero rows when collapsed, bypassed spring disclosure animations above threshold, and paginated huge **Staged Changes** / **Changes** lists with a **Show More** control (resetting on collapse).
- **Search results disappearing on query changes ([#55](https://github.com/AwAUI/AwA.Code/issues/55)):** Bound `SearchPanel` virtualization directly to `ScrollController.ReactiveOffsetY` (eliminating stale scroll-state drift), added stable reconciler keys across banners and results, reset scroll to row 0 immediately on query changes without a blank spacer flash, cleared stale results on cancellation/error, and switched `SearchVirtualRow` dispatch to typed `TryGetValue` accessors.
- **Recent Commits hover card bottom clipping ([#57](https://github.com/AwAUI/AwA.Code/issues/57)):** Enabled `AvoidCollisions = true`, `CollisionPadding = 8f`, and `Sticky = PopperSticky.Always`, and constrained `max-height` with `var(--aw-popper-available-height, calc(100vh - 16px))`.
- **Duplicate vertical scrollbar in diff right pane ([#58](https://github.com/AwAUI/AwA.Code/issues/58)):** Suppressed `DiffEditor`'s secondary `[data-slot="arc-diff-overview"]` strip across `.wb-scm-diff-view`, `[data-slot="saved-diff-view"]`, and `[data-slot="extension-diff-view"]`, leaving a single interactive scrollbar on the right editor pane.

## [v0.1.19] - 2026-12-21

### Added

- **Extension `editor/title` navigation actions in editor tab strips:** Rendered extension-contributed `editor/title` (`navigation` group) toolbar buttons directly in editor tab strips (`Workbench.Layout.TabStrip`), respecting `when` and `enablement` expressions so extensions such as AwAUI Studio expose Live Preview and Run buttons alongside editor actions.
- **Extension `explorer/context` menu contributions:** Added `explorer/context` extension menu rendering for files and folders in `ExplorerContextMenu`, passing the target file/folder URI with `resourceScheme`, `resourceFilename`, `resourceExtname`, `resourceLangId`, and `explorerResourceIsFolder` context keys.
- **Preview & toolbar codicon mappings:** Extended `ExtensionIconResolver` with SVG mappings for `$(open-preview)`, `$(preview)`, `$(eye)`, `$(flame)`, `$(zap)`, `$(trash)`, `$(device-camera)`, `$(output)`, and `$(split-horizontal)`.

## [v0.1.18] - 2026-12-21

### Added

- **Live Markdown block editor & bidirectional scroll sync:**
  - Added `MarkdownBlockEditor` and `MarkdownScrollSyncMapper` in `AwA.Code.Core` for extracting editable 1-based source regions, building exact `EditorDocumentEdit` replacements, and mapping scroll positions bidirectionally between source editors and rendered previews.
  - Added the `markdown.openEditor` command (`primary+alt+m`) and enhanced `MarkdownPreviewView`, `Workbench.MarkdownPreview`, and `EditorPane` with inline block editing and synchronized scrolling.
- **Terminal surface IME bridge:** Added `TerminalSurfaceImeBridge` in `TerminalPanel` to track cursor geometry, manage preedit composition state, and clear composition cleanly on blur.
- **Explorer middle-click open:** Middle-clicking a file row in Explorer now opens it directly (`OnExplorerFileRowMiddleClickedOnUi`), matching standard tab/editor opening behavior.
- **Windows `ExtendClientArea` custom window chrome:** Updated `Workbench.ResolveWindowDecorations` to use `WindowDecorations.ExtendClientArea` on Windows and declare `data-window-region` attributes (`caption`, `minimize`, `maximize`, `close`, `client`) so native dragging, top-edge auto-maximize, edge snapping, and Windows 11 Snap Layouts work seamlessly with custom chrome.

### Changed

- **AwAUI 0.3.0 & AwAUI.Arc 0.3.0:** Upgraded `AwAUI.Desktop.App` and `AwAUI.WebView.Desktop` to `0.3.0` (migrating to `Platform.Files`, `AppTheme.Use("arc")`, and streamlined `AwAUI.Desktop.App` bootstrap), and upgraded all `AwAUI.Arc.*` packages from `0.1.16` to `0.3.0`.

### Fixed

- **Windows LSP file URI normalization & Ctrl+Click deduplication ([#41](https://github.com/AwAUI/AwA.Code/pull/41)):** Normalized Windows percent-encoded LSP `file://` URIs and deduplicated Ctrl+Click definition targets across `WorkspaceEditTransaction`, `EditorHoverAndNavigationProviders`, `WorkspaceLanguageServiceManager`, and `Workbench.LanguageServices`.

## [v0.1.17] - 2026-12-19

### Added

- **Single-instance window reuse & empty-window secondary launches ([#35](https://github.com/AwAUI/AwA.Code/issues/35), [#36](https://github.com/AwAUI/AwA.Code/issues/36)):**
  - Added profile-scoped `SingleInstanceGuard` coordination in `Program.cs` with secondary-instance CLI path pre-resolution (`WorkbenchOptions.PrepareArgumentsForSingleInstanceForwarding`) and serialized activation handling (`MultiWindowCoordinator.HandleSecondaryInstanceArgumentsAsync`).
  - Opening a folder or `.code-workspace` that is already open—via CLI, OS shell / Windows Taskbar Jump List, Recent list, Welcome view, Open Folder picker, or `OpenFolderInNewWindowAsync`—now restores (if minimized) and activates the existing window instead of spawning a duplicate.
  - Launching AwA.Code without folder arguments while a workspace window is already open now opens a clean empty new window rather than duplicating or refocusing the restored workspace, while first launch with no open windows continues to restore the most recent workspace.

### Fixed

- **Windows Taskbar "New Window" Workspace Trust prompt for `System32` ([#37](https://github.com/AwAUI/AwA.Code/issues/37)):** Stopped `WorkbenchCompositionRoot.ComposeWindow` from falling back to `Directory.GetCurrentDirectory()` when `StartEmptyWindow` is enabled without an explicit `InitialPath`, keeping empty windows on `EmptyWorkspaceConfigurationTarget.Instance` with no spurious trust prompt.
- **Light Modern theme surfaces and contrast ([#34](https://github.com/AwAUI/AwA.Code/issues/34)):** Introduced semantic `--wb-*` CSS surface, border, badge, and status tokens across Dark Modern, Light Modern, and High Contrast Dark themes (`Workbench.css`), migrated `SettingsView` / `SettingsModal`, `SourceControlView`, `DebugPanel`, and `ExplorerContextMenu` off hardcoded dark colors, and added light/high-contrast overrides for context menus (`.wb-ctx-menu`), Code Actions, Rename box, count badges (`.wb-ext-badge-*`), SCM rows, and Welcome card progress tracks.
- **Image preview "Fit to Window" crash ([#38](https://github.com/AwAUI/AwA.Code/pull/38)):** Replaced guarded union `switch` cases in `ImagePreviewView.TryGetNaturalDimensions` with typed `TryGetValue` checks to avoid `.NET 11.0.100` invalid IL generation under JIT and Native AOT.
- **Linux explicit Wayland / X11 host selection ([#39](https://github.com/AwAUI/AwA.Code/pull/39)):** Evaluated `WAYLAND_DISPLAY` and `AWAUI_LINUX_BACKEND=wayland|x11` prior to platform creation in `Program.cs`, set `PreferGtkHostOnWayland = false` during WebView registration, and scoped platform/builder lifetimes cleanly.
- **Windows Extension Host build failure ([#40](https://github.com/AwAUI/AwA.Code/issues/40)):** Updated `src/AwA.Code.ExtensionHost/build.mjs` to skip marking entry points and absolute Windows paths as `external` in `createCodeOssResolverPlugin`, and enabled `shell: true` when spawning `npm` / `npx` on Windows.

## [v0.1.16] - 2026-12-19

### Added

- **Native Extension Webview SDK (Protocol v2):**
  - Added `WebviewPanel`, `WebviewPanelOptions`, `WebviewViewColumn`, and `ExtensionWindow.CreateWebviewPanel(...)` in `AwA.Code.Extensibility`, enabling Native AOT C# extensions to create interactive editor-area Webviews with `acquireVsCodeApi()` messaging, theme CSS variables, visibility events, and automatic tab cleanup on host teardown or extension disable (`ExtensionRuntime.UiContributions`, `Workbench.Webviews`).
- **First-class `.awaui` and auxiliary language recognition:**
  - Promoted `.awaui` out of `xml` to a built-in `awaui` language descriptor in `LanguageRegistry` so opening `.awaui` files automatically starts `awaui-lsp` with full semantic syntax highlighting and zero manual `files.associations`.
  - Added built-in `toml` (`Cargo.toml`, `pyproject.toml`), `gomod` (`go.mod`, `go.work`), `gosum` (`go.sum`), and `sln` (`.sln`) language descriptors alongside dedicated file badges in Explorer and editor tabs (`Workbench.Layout`, `Workbench.css`).
- **Expanded LSP presets & zero-config DAP adapter resolution:**
  - Added built-in `gopls` (`Go`) and `rust-analyzer` (`Rust`) presets in `LanguageServerPresets`.
  - Extended `DebugSessionManager` and `Workbench.Debug` to resolve official native extension debug adapter types out of the box: `awa-debugpy` (`debugpy`), `awa-node` (`pwa-node`), `awa-delve` (`dlv dap`), and `awa-lldb` (`lldb-dap` / `codelldb`).

## [v0.1.15] - 2026-12-18

### Added

- **External file/folder activation & multi-window routing:**
  - Added CLI target path parsing in `Program.cs` and cross-process IPC routing in `MultiWindowCoordinator` so opening files or folders from the command line, OS file associations, or desktop file managers focuses an existing matching workspace window or launches a cleanly routed window.
  - Updated `scripts/package-release.mjs` packaging metadata to support external file and folder activation.
- **Dynamic LSP language rebinding:**
  - Added dynamic language-server rebinding in `WorkspaceLanguageServiceManager` and `Workbench.LanguageServices` so changing an open document's language mode or saving an untitled buffer under a new file extension rebinds the corresponding language server and synchronizes document state automatically.
- **Native extension sample & integration tests:**
  - Expanded the `hello-native` Native AOT sample extension and added dedicated end-to-end and unit tests (`ExternalFileActivationTests`, `WorkbenchNativeExtensionTests`, and expanded `AwaCSharpDevKitEndToEndTests`, `ExtensionHostUiBridgeTests`, and `WorkbenchLspIntegrationTests`).

### Fixed

- **File lifecycle & first-run welcome handling:** Hardened open/save/rebind edge cases in `Workbench.FileLifecycle`, suppressed the first-run welcome flow when launched with explicit file or folder arguments (`Workbench.FirstRunWelcome`, `WorkbenchOptions`), and resolved minor edge cases in `Explorer` and `VsCodeImportDialog`.

## [v0.1.14] - 2026-12-18

### Added

- **Built-in `vscode.git` & `vscode.git-base` extension compatibility layer ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):**
  - Bundled built-in `vscode.git` (API v1) and `vscode.git-base` compatibility extensions in the Node Extension Host and recognized built-in extension dependencies (`vscode.git`, `vscode.git-base`, `vscode.typescript-language-features`) in `ExtensionAvailabilityEvaluator` so Git and AI commit-message extensions (such as WTF Commit, Commit Sage, Commit Copilot, and GitLens) install and activate without `MissingDependency` errors.
  - Added Native AOT-safe Host ↔ Extension Host Git/SCM synchronization (`syncGitState`, `gitSetInputBox`, `gitExecuteAction`) bridging open repositories, branch/upstream/ahead-behind metadata, `indexChanges`/`workingTreeChanges`/`untrackedChanges`/`mergeChanges`, bidirectional commit message `inputBox.value` streaming, and `status`/`diff`/`add`/`revert`/`commit`/`push`/`pull`/`fetch`/`checkout`/`log` operations.
  - Added Source Control `scm/title` extension toolbar menu rendering (with command icon parsing), `scmProvider` / `gitOpenRepositoryCount` / `git.enabled` / `git.state` context keys, and extension command forwarding for `workbench.view.scm`, `workbench.action.openSettings` (with query), `git.undoCommit` (with repository URI), and core Git commands.
- **Full VS Code `tasks.json` `presentation` & `ShellQuotedString` support ([#31](https://github.com/AwAUI/AwA.Code/issues/31)):**
  - Added parsing and validation for all standard VS Code `presentation` properties (`reveal`, `echo`, `focus`, `panel`, `showReuseMessage`, `clear`, `group`, `close`, `revealProblems`) and `ShellQuotedString` argument objects (`{ value, quoting }`) without spurious unsupported-field warnings.

### Changed

- **AwAUI.Arc 0.1.16 ([#22](https://github.com/AwAUI/AwA.Code/issues/22), [#26](https://github.com/AwAUI/AwA.Code/issues/26), [#28](https://github.com/AwAUI/AwA.Code/issues/28), [#29](https://github.com/AwAUI/AwA.Code/issues/29), [#33](https://github.com/AwAUI/AwA.Code/issues/33)):** Upgraded all `AwAUI.Arc.*` packages from `0.1.15` to `0.1.16`, bringing:
  - Code folding cache invalidation (`_viewLineCache`, `_indentGuidesCache`, `_activeGuideCache`) on fold/unfold and `cursor-pointer`/`cursor-default` gutter hover cursors ([#33](https://github.com/AwAUI/AwA.Code/issues/33)).
  - Proportional-font ASCII advance uniformity verification in `CodeEditorTextMetrics` so non-monospace fonts no longer overlap ASCII characters ([#22](https://github.com/AwAUI/AwA.Code/issues/22)).
  - Stronger contrast for the active Find match vs. other search highlights in default Dark Modern and Light themes without inactive-selection washout ([#28](https://github.com/AwAUI/AwA.Code/issues/28)), and responsive width clamping so the Find overlay is no longer clipped in narrow/split editors ([#29](https://github.com/AwAUI/AwA.Code/issues/29)).
  - Clickable and draggable Diff Viewer overview ruler / scrollbar diff markers to jump directly to diff hunks ([#26](https://github.com/AwAUI/AwA.Code/issues/26)).
- **Large extension TreeView virtualization & bounded expansion ([#32](https://github.com/AwAUI/AwA.Code/issues/32)):** Added flattened row memoization, viewport virtualization for large trees (>120 visible rows), and bounded concurrent auto-expand (`MaxAutoExpandedNodes = 64`) in `ExtensionTreeView` so massive test suites (paired with `awacode.csharp v0.3.1` in [AwA.Extensions v0.2.0](https://github.com/AwAUI/AwA.Extensions/releases/tag/v0.2.0)) expand and scroll smoothly without stalling the UI thread.

### Fixed

- **Windows shell tasks with PowerShell chaining and quoted MSBuild properties ([#31](https://github.com/AwAUI/AwA.Code/issues/31)):** Defaulted Windows `"type": "shell"` tasks to PowerShell (`pwsh.exe` / `powershell.exe -NoProfile -Command`, falling back to `cmd.exe` only when PowerShell is unavailable) and preserved `;` chaining and balanced-quoted arguments such as `-p:PublishDir="..."` without corrupting MSBuild invocations (`MSB1008`).
- **Recent Commits hover card sizing and clipping ([#24](https://github.com/AwAUI/AwA.Code/issues/24)):** Applied explicit bounded width (`320px`, `max-width: 360px`) and scrollable height (`max-height: 460px; overflow-y: auto`) to the Recent Commits details hover card so long commit messages wrap cleanly and never get cut off.

## [v0.1.13] - 2026-12-18

### Added

- **Official publisher namespace protection:** Open VSX registry entries claiming the official `awacode` publisher namespace are no longer trusted as official packages, since official AwA.Code extensions ship only as GitHub Release assets of [AwAUI/AwA.Extensions](https://github.com/AwAUI/AwA.Extensions). Such entries are hidden from marketplace search and recommended results, blocked from installation with an explanatory message, and never used as update sources for installed official extensions.

### Changed

- **AwAUI 0.2.26 & AwAUI.Arc 0.1.15:** Upgraded all `AwAUI.*` runtime, desktop, and WebView packages from `0.2.25` to `0.2.26` and all `AwAUI.Arc.*` editor, terminal, and control packages from `0.1.14` to `0.1.15`.

## [v0.1.12] - 2026-12-18

### Added

- **Native C# (NativeAOT) Extension Host & SDK (`AwA.Code.Extensibility`):** Added an out-of-process NativeAOT C# extension host runtime (`ExtensionRuntime.NativeHosts`, `VsixPackageInspector.NativeMain`) and the `AwA.Code.Extensibility` SDK (`AwaExtensionHost`, `ExtensionContext`, `ExtensionWindow`, `ExtensionWorkspace`, `HostConnection`) with a `hello-native` sample extension, dual-entry host selection (`extensions.native.enabled` and per-extension `extensions.preferredHost` overrides), and dedicated unit/integration tests.
- **Multi-repository Git support & `git.repositoryScanMaxDepth` ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):**
  - Added built-in `git.repositoryScanMaxDepth` configuration (default `1`, range `-1..20`, with Settings UI support and live workspace rescanning) and bounded breadth-first multi-repository discovery (`DiscoverRepositoriesAsync`) supporting nested repositories, Git worktrees, and submodules while skipping symlinks and build/dependency directories.
  - Added a collapsible **Repositories** section and active-repository QuickPick switcher in Source Control when two or more repositories are discovered in a workspace, synchronized Git Graph refresh on repository switch, longest-prefix repository resolution for editor gutter indicators and inline Git blame, merged Explorer Git status badges across all repositories, and aggregate Activity Bar change counts.
- **Recent Commits right-click context menu & Git commit actions ([#25](https://github.com/AwAUI/AwA.Code/issues/25)):** Added a right-click context menu on Recent Commits rows with **Copy Commit Hash**, **Copy Short Hash**, **Copy Commit Message**, **View Commit Details** (opening and selecting the commit in Git Graph), **Create Branch from Commit...**, **Checkout Commit (Detached HEAD)**, **Cherry-Pick Commit**, **Revert Commit**, and **Reset Current Branch to Here** (**Soft** / **Mixed** / **Hard**, with explicit confirmation for hard resets).
- **Linux AppImage release packaging ([#23](https://github.com/AwAUI/AwA.Code/issues/23)):** Added `.AppImage` generation (`linux-x64` and `linux-arm64`) to `scripts/package-release.mjs` and the GitHub Actions release workflow, included in `SHA256SUMS.txt` and `update-manifest.json`.

### Changed

- **Recent Commits UX & rich hover details ([#24](https://github.com/AwAUI/AwA.Code/issues/24)):** Expanded the **Recent Commits** section by default with automatic history loading, removed inline short commit hashes from rows so commit subjects have full horizontal width, and added an interactive hover card displaying the full commit subject and body, author and timestamp, on-demand `+X / -Y` diff line statistics (`git show --numstat`), full commit hash, and quick **Copy Hash** / **Copy Message** buttons.
- **Diff viewer auto-scroll to first change ([#26](https://github.com/AwAUI/AwA.Code/issues/26)):** Automatically scrolls and focuses on the first diff hunk when opening a Git or saved-file diff view.

### Fixed

- **Windows Extension Host build SHA-256 mismatch on CRLF checkouts ([#30](https://github.com/AwAUI/AwA.Code/issues/30)):** Configured `src/AwA.Code.ExtensionHost/build.mjs` to enforce `core.autocrlf=false` and `core.eol=lf` when initializing and checking out the cached upstream Code OSS sparse clone, and added automatic LF re-checkout recovery for existing CRLF-polluted caches.
- **Source Control toolbar hover tooltips ([#27](https://github.com/AwAUI/AwA.Code/issues/27)):** Wrapped the Git action buttons above the commit message input (Pull, Push, Fetch, Stash, Merge Branch, Amend, Undo Last Commit, and Abort Merge) in native `Tooltip` components so descriptive tooltips display on hover.

## [v0.1.11] - 2026-12-18

### Changed

- **AwAUI 0.2.25 & Metal rendering fluidity:** Upgraded all `AwAUI.*` runtime, desktop, and WebView packages from `0.2.22` to `0.2.25`, bringing expanded 64-slot O(1) LRU glyph fast buckets (eliminating per-frame bucket thrashing and temporary array allocation storms), deferred swapchain drawable acquisition after CPU frame recording, Metal triple buffering by default (`maximumDrawableCount = 3`), cached capsule stroke polyline flattening, batched `FrameGraph` reordering, and the Windows DirectWrite `gasp` table rendering fix.
- **AwAUI.Arc 0.1.14 & smooth native scrolling:** Upgraded all `AwAUI.Arc.*` editor, terminal, and UI control packages from `0.1.13` to `0.1.14`, bringing 1:1 immediate trackpad/gesture scrolling with `MayBegin` animation cancellation, future-viewport accumulation for smooth discrete mouse-wheel scrolling, Retina physical-pixel sub-pixel visual scrolling, display-refresh-aligned (`UIHost.FrameCompleted`) editor animation frames, cached minimap `DisplayList` rendering, and reduced scroll-time layer invalidation.
- **Native AOT runtime speed:** Switched default Native AOT `OptimizationPreference` from `Size` to `Speed` in `AwA.Code.Desktop.csproj` (still overridable via `-p:OptimizationPreference=`) so hot rendering, text shaping, and editor paths get full native inlining and code generation.

### Fixed

- **Eliminated active-window GC & cache-clear hitches after opening files:** `RunEditorLoadSettleGcOnUi` in `Workbench.Memory.cs` no longer clears active-window `TextEngine`/GPU caches or runs a blocking compacting Gen2 GC on the UI thread 2.5 seconds after opening a file; it now trims inactive editor caches and requests a non-blocking background optimized GC, deferring full aggressive host cache trimming and compacting GC until window blur.

## [v0.1.10] - 2026-12-18

### Added

- **Official Extensions section in Extensions sidebar:** Added a collapsible **Official Extensions** (`@official`) section between **Installed** and **Recommended**, powered directly by official [AwAUI/AwA.Extensions](https://github.com/AwAUI/AwA.Extensions) GitHub Releases (`catalog.json`, `SHA256SUMS.txt`, and deterministic `.vsix` packages).
- **Native AOT-safe official release client (`OfficialExtensionCatalogClient`):** Fetches the latest official extensions catalog from GitHub Releases (with HTTPS/loopback protocol enforcement, bounded responses, safe redirect validation, and constant-time SHA-256 verification on downloaded VSIX packages), falling back to a local `AwA.Extensions/artifacts/catalog.json` checkout during local development.
- **One-click official install, detail view, and updates:** Clicking any official extension opens the full Extension Detail tab with its icon, verified publisher badge, metadata, and README; supports one-click install/update from GitHub Releases, unified extension update checks across official releases and Open VSX, `@official` search/filter menu presets, and a user-scoped `awacode.extensions.officialFeedUrl` setting.

## [v0.1.9] - 2026-12-17

### Changed

- **Faster startup & first frame:**
  - Arc and Workbench stylesheets are now pre-registered in exact cascade order and pre-parsed on background cores, and system font directories plus the welcome logo are prewarmed in parallel, so window creation and the first rendered frame no longer block on stylesheet parsing or font discovery.
  - Unix login-shell environment capture (`zsh`/`bash` startup) now runs off the UI thread as a background task, so launching the app never stalls behind slow shell profiles.
- **Smaller & leaner Native AOT builds:** Enabled aggressive size and trimming switches for published binaries (identical method body folding, system resource keys, and disabled EventSource, metrics, debugger, startup-hook and binary formatter support), and trimmed unused Metal runtime shader compilation assets on Apple Silicon (`osx-arm64`).
- **Memory reclamation:** Tightened mounted-editor-pane reclamation, memory trim hooks, and configuration/editor settings resolution paths to reduce retained memory and allocation churn.
- **AwAUI.Arc 0.1.13:** Updated all `AwAUI.Arc.*` editor, terminal, and control packages to `0.1.13`.

### Fixed

- **Localization startup cost:** Interpolating localized messages whose arguments are plain strings no longer triggers lazy `CultureInfo.CurrentCulture` / ICU table initialization during startup; those templates now format with the invariant culture.

## [v0.1.8] - 2026-12-17

### Added

- **Source Control & Git Pro workflows ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):**
  - Compact folder-based change tree in Source Control with collapse/expand and folder-level batch stage/unstage actions.
  - Multi-select staging/unstaging and discard-all workflows with dirty-buffer safety guards.
  - Branch merge and merge-conflict abort workflows in Source Control.
  - Inline end-of-line Git blame hints for the active line with a toggleable setting (`git.inlineBlame.enabled`).
  - File History entry points in Explorer and Source Control context menus that reveal commit history in the Timeline view.
- **Windows taskbar Jump List:** Added native Win32 taskbar Jump List integration (`WindowsJumpListService`) for recent workspaces alongside `AppUserModelID` registration in the Windows installer.

### Fixed

- **In-file Find & Replace input box ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):** Fixed the Find and Replace search input boxes collapsing into a narrow white-bordered rectangle caused by missing editor overlay Tailwind utility rules (`w-48`, etc.) in `AwAUI.Arc.Editor.Controls`.
- **Extension Host Node.js 20+ startup compatibility ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):** Adapted Code OSS `nodeCompileCache.ts` (`enableCompileCache` / `flushCompileCache` / `getCompileCacheDir`) and `import.meta.dirname` with esbuild `target: 'node20'` so `extHostProcess.mjs` no longer exits immediately at ESM module load time on Node.js 20.x or 22.0–22.9. Added explicit `NODE_VERSION_UNSUPPORTED` reporting when Node.js is below v20.
- **Extension Host stderr capture & Output panel logging ([#19](https://github.com/AwAUI/AwA.Code/issues/19)):**
  - Switched premature startup exit handling in `bridge.ts` to wait for `close` so buffered `stderr`/`stdout` is fully captured instead of racing pipe flush, and forwarded Extension Host `stderr` live through the bridge.
  - Wired Extension Host startup details (resolved Node executable, bundle path, PIDs, Node version), live `[stderr]` output, startup failures, and unexpected disconnects into the built-in **Extension Host** channel in the Output panel.
  - Updated the Extensions sidebar warning banner to wrap cleanly with full hover text and a one-click **View Output** button that opens the **Extension Host** Output channel directly.
- **Webviews & localization:** Refined extension webview lifecycle handling and completed additional localized workbench labels.

## [v0.1.7] - 2026-12-17

### Changed

- **AwAUI 0.2.22 & NuGet packaging:** Migrated all `AwA.Code` desktop, design, and CI/release builds from local source project references to published `AwAUI.*` (`0.2.22`) NuGet packages, keeping `AwAUI.Arc.*` updated to `0.1.12`.
- **First-run particles rendering:** Replaced the CPU `Bitmap` offscreen particle rasterization and per-frame texture upload in `FirstRunParticles` with AwAUI `0.2.22` batched `DrawingContext.FillCircles(ReadOnlySpan<CircleInstance>)` submission, improving HiDPI (`@2x`) frame speed by **5.68×** (and UI paint recording by **3.30×–5.08×**) with crisp native resolution rendering.
- **Editor & terminal batch rendering (via `AwAUI.Arc` `0.1.12`):** Picks up batched `DrawingContext` rendering across `CodeEditorSurface` (squigglies, dotted/dashed decorations, indent guides, selections, minimap bars, whitespace dots/tabs, overview ruler markers) and `TerminalView` / `TerminalBuiltInGlyphs` (background runs, search/selection highlights, underlines, and TUI box/block glyphs), plus zero-allocation `RawLineTokens` views for background tokenization and bracket-pair updates.

### Fixed

- **Memory:** Opening a file allocates about half as much as before. Each CodeLens refresh used to read up to 160 peer workspace files as strings just to count references; those files are now decoded into pooled buffers. Opening 12 typical C# files dropped from ~710 MB to ~355 MB allocated.
- **Memory:** About 3 seconds after editors stop opening, a single garbage collection now releases the memory left behind by loading them and returns the freed pages to the operating system. Automatic collections (after startup, when the window loses focus, and after loading files) now give memory back to the operating system instead of keeping it reserved for the app.
- **Localization & IME:** Includes localized workbench services and large-file/binary notices alongside `AwAUI.Arc` `0.1.12` IME preedit caret and highlighting snapshot fixes.

## [v0.1.6] - 2026-12-17

### Changed

- **Display language:** The remaining hardcoded Chinese strings across the workbench now follow the selected display language ([#3](https://github.com/AwAUI/AwA.Code/issues/3)). This covers editor context menus, all built-in command titles, CodeLens reference counts, hover and navigation labels, peek views, update notifications, Git blame and conflict actions, source control diff labels, the status bar pickers, tab and editor toolbar menus, save dialogs, debug, tasks, theme and keybinding editors, and the manage menu.

### Fixed

- **Editor:** Lines below the initial viewport are now syntax-colored and laid out correctly when a file is first opened, instead of only after scrolling ([#14](https://github.com/AwAUI/AwA.Code/issues/14), via AwAUI.Arc 0.1.11).
- **Extension webviews:** Sidebar and editor webviews now load on Windows and Linux. The WebView2 and WebKitGTK backends advertised custom scheme support without implementing it, so every extension webview failed to load — most visibly the Claude Code extension's Sessions view ([#15](https://github.com/AwAUI/AwA.Code/issues/15)).
- **Linux input:** Fixed three X11/XI2 defects that could make the window impossible to click on Ubuntu ([#5](https://github.com/AwAUI/AwA.Code/issues/5)): duplicate master/slave device events (a single title-bar click was misread as a double click), silently failed XI2 event selection dropping all pointer input while rendering continued, and a missing pointer-ungrab before window manager move/resize.
- **Linux diagnostics:** `AWAUI_LINUX_LOG` now records backend selection and fallback reasons, session type, display scale, XI2 selection results, the GL renderer, and accessibility bridge status to help diagnose remaining Linux input and rendering reports.
- Repeated workspace file lookups no longer allocate unnecessarily, restoring the zero-allocation behavior covered by the performance tests.

### Verification

- Full test suite passes (1116 tests) with zero build warnings and clean AOT/trim analyzer output. The X11 input paths and the WebView2 custom scheme implementation still require on-device confirmation on Ubuntu and Windows; please report results in [#5](https://github.com/AwAUI/AwA.Code/issues/5) and [#15](https://github.com/AwAUI/AwA.Code/issues/15).

## [v0.1.5] - 2026-12-16

### Changed

- Search, source control, the debug console, and more workbench commands now follow the selected display language.

### Fixed

- Opening a document can now start the extension host and activate trusted language extensions. Vue (Official) v3.4.2 starts from `.vue` files in trusted workspaces and provides template completions, TypeScript member completions, and go to definition.
- Terminal context menus stay above the panel resize handle, and Explorer menus stay inside the window near the right edge.
- Closing a window no longer tries to reopen an editor whose document has already been released.
- Installing the shell command on Linux now works when the target launcher does not yet exist.
- Repeated settings lookups for the same file avoid redundant path conversions on Windows.

## [v0.1.4] - 2026-12-16

### Changed

- **First-run setup:** The welcome screen now assembles the AwA Code logo from animated particles. The animation reuses a bounded drawing buffer, releases its resources when setup closes, and displays a still logo when motion is reduced or turned off.
- **Display language:** More workbench labels and messages now follow your language preference, including those in the Git graph, terminal, keyboard shortcuts editor, notifications, and file previews.
- **Explorer:** Drag section headers to reorder views in the Explorer sidebar.

### Fixed

- Workspace trust changes now reach running extension hosts, so extensions see the updated trust state without a restart.
- Extension host diagnostic buffers are now bounded to limit memory growth during long sessions.

## [v0.1.3] - 2026-12-16

### Added

- **Display language:** AwA Code now follows the system display language by default, with English and Simplified Chinese built in. Use **Help → Configure Display Language** to set a preference for the next launch, or pass `--locale en` to override it for one launch.
- **First-run setup:** A full-window, three-step guide lets you choose a display language, optionally import settings, shortcuts, and snippets, then open the workbench. Workspace Trust appears separately after setup and never grants trust automatically.
- **Community language packs:** Browse and install data-only workbench language packs from Open VSX, or install a local VSIX. A separate enable action is required. Packs cannot replace built-in languages or security prompts, and missing translations fall back to built-in English.
- **Extension localization:** The display language is shared with the extension host, with support for `package.nls` and `vscode.l10n.t` and fallback to the extension's original text.
- **Experimental extension webviews:** Trusted Node extensions can open webview editor panels and sidebar views in the system webview, with scoped local resources, two-way messaging, page state, and basic theme variables.
- **macOS command-line setup:** Opening AwA Code from Applications can register `awacode` in the current user's `~/.local/bin` without admin access, overwriting an existing command, or modifying shell configuration.

### Fixed

- The status-bar spinner animates while checking for application updates.
- Regular VSIX packages can contain individual files larger than the former per-file limit. Inspection and installation still enforce the 2 GiB total uncompressed limit and existing manifest limits.

### Verification

- The first-run flow was verified on macOS. An end-to-end installation and first launch on a fresh English Windows profile has not yet been verified ([#3](https://github.com/AwAUI/AwA.Code/issues/3)).

## [v0.1.2] - 2026-12-15

### Fixed

- **Windows initial-frame scaling** ([#1](https://github.com/AwAUI/AwA.Code/issues/1)): Synchronize the render target with the window's actual DPI and client-area pixel size before the first frame is drawn, preventing the first frame from being stretched at a stale size. The 4K, 150% scaling scenario still needs to be verified on a physical Windows machine.
- **Explorer interactions** ([#2](https://github.com/AwAUI/AwA.Code/issues/2)): Double-click an empty area of the file tree to enter a new file name directly. After selecting a file or folder, F2 rename, cut, copy, paste, and confirmed-delete shortcuts are supported.
- **Startup workspace restoration** ([#2](https://github.com/AwAUI/AwA.Code/issues/2)): Launching from the installation directory without arguments no longer treats the installation directory as a workspace. By default, the most recently opened workspace that still exists is restored. Setting `window.restoreWindows` to `none` disables restoration, while explicit paths and `--new-window` retain their previous behavior.
- **macOS launch environment:** When launched from Finder or Spotlight, AwA Code reads the login shell environment, improving discovery of development tools such as Node.js and preventing the filesystem root from being opened as a workspace by mistake.

### Added

- **`awacode` command-line entry point:** Added install and uninstall commands to the Command Palette, with support for `--help`, `--version`, `--goto`, `--diff`, `--new-window`, and `--wait`.

### Changed

- Updated the extension marketplace layout and extension details page, and improved animations and presentation in the activity bar, workbench switching, Git graph, and other interfaces.

## [v0.1.1] - 2026-12-15

Patch release: adds native installers for each platform, improves standalone Extension Host build distribution, and fixes false blocking by VSIX security limits when installing large, real-world Open VSX extension packages.

### Fixed

- **Extension marketplace and VSIX installation limits:** Increased the default `VsixSecurityLimits` (`MaxEntryCount`: `5,000` -> `50,000`, `MaxArchiveBytes` and Open VSX `DefaultMaxPackageBytes`: `100 MiB` -> `512 MiB`, `MaxEntryUncompressedBytes`: `25 MiB` -> `256 MiB`, `MaxTotalUncompressedBytes`: `200 MiB` -> `2 GiB`, `MaxManifestBytes`: `2 MiB` -> `8 MiB`). This fixes errors such as `VSIX archive entry count exceeds limit (5000)` or package-size limit failures when installing real-world extensions that contain large numbers of icons or language-service resources, including `jakubkozera.csharp-dev-tools`, `muhammad-sammy.csharp`, `redhat.java`, and `vmware.vscode-spring-boot`.
- **In-app automatic update compatibility:** In-place self-updates on Windows now preserve Inno Setup uninstall metadata (`unins*`). The update client also automatically excludes `.exe` / `.dmg` / `.deb` / `.rpm` native installers when matching assets, ensuring that the corresponding archive is always selected as the in-app update payload.

### Added

- **Native installers for all platforms:** In addition to the portable / auto-update archives, native installers were added for all six desktop targets:
  - Windows (`win-x64` / `win-arm64`): Inno Setup per-user installers (installed to `%LOCALAPPDATA%\Programs\AwA Code`, requiring no administrator privileges and compatible with in-app self-updates);
  - macOS (`osx-arm64` / `osx-x64`): signed and notarized `.dmg` images (drag `AwA Code.app` to `Applications`);
  - Linux (`linux-x64` / `linux-arm64`): `.deb` and `.rpm` system packages (installed to `/opt/awa-code`, registering `/usr/bin/awa-code` and a desktop entry).
- **Standalone Extension Host automatic build integration:** Supports standalone copying of runtime dependencies with `--standalone` (avoiding cross-platform symbolic-link issues), and automatically packages and syncs the Extension Host to the output directory through incremental MSBuild targets during local `dotnet build` / `dotnet publish`.

### Release Assets

| Platform | Native installer | Portable / auto-update package |
| --- | --- | --- |
| Windows x64 | `AwA.Code-Setup-0.1.1-win-x64.exe` | `AwA.Code-0.1.1-win-x64.zip` |
| Windows ARM64 | `AwA.Code-Setup-0.1.1-win-arm64.exe` | `AwA.Code-0.1.1-win-arm64.zip` |
| macOS Apple Silicon | `AwA.Code-0.1.1-osx-arm64.dmg` | `AwA.Code-0.1.1-osx-arm64.zip` |
| macOS Intel | `AwA.Code-0.1.1-osx-x64.dmg` | `AwA.Code-0.1.1-osx-x64.zip` |
| Linux x64 | `AwA.Code-0.1.1-linux-x64.deb`, `AwA.Code-0.1.1-linux-x64.rpm` | `AwA.Code-0.1.1-linux-x64.tar.gz` |
| Linux ARM64 | `AwA.Code-0.1.1-linux-arm64.deb`, `AwA.Code-0.1.1-linux-arm64.rpm` | `AwA.Code-0.1.1-linux-arm64.tar.gz` |
| Checksums and update manifest | `SHA256SUMS.txt`, `update-manifest.json` | — |

## [v0.1.0] - 2026-12-15

The first public release of AwA Code: a cross-platform native desktop code editor built with **.NET 11 / C# 15**, **AwAUI**, and **AwA.Arc**, fully validated with **zero Native AOT & Trimming warnings**.

### Highlights

- **Native desktop workbench and multi-window support:** Custom frameless windows, a top menu bar, activity bar, primary and secondary sidebars, Zen Mode, centered layout, independent multi-window lifecycle coordination, complete built-in color themes, and compact / default / comfortable layout densities.
- **Editor and language capabilities:** Shared document buffers and nested binary split layouts; multi-cursor editing, code folding, minimap, snippets, and Emmet expansion; offline syntax highlighting and local completion; full LSP integration (diagnostics, hover, completion, definition / implementation / references / rename, code actions, Inlay Hints, Signature Help, Call / Type Hierarchy, and Peek View); and live side-by-side Markdown preview plus image and binary file preview.
- **Workspaces, configuration, and first-run import:** Support for folders and `.code-workspace` multi-root workspaces, atomic saves and disk-conflict detection, crash recovery (Hot Exit), layered JSONC settings and a visual settings interface, keyboard shortcuts editor, workspace trust management, and one-click first-run import of settings from VS Code / Cursor / Windsurf / Trae / Kiro / Antigravity.
- **Git, tasks, debugging, and terminal:** Built-in real Git integration (status, staging, per-hunk Diff/Hunk patches, branches, Stash, commit history, Blame, editor inline gutter diffs, Git Graph commit visualization, and merge-conflict actions); `tasks.json` task orchestration and problem matchers; a DAP-based debugger (supporting `.NET netcoredbg`, `Python debugpy`, and `Node.js`); and a multi-session integrated terminal (macOS/Linux kernel PTY and Windows ConPTY).
- **Extension system:** Local VSIX lifecycle management (security validation, trust authorization, install / upgrade / rollback / uninstall), Open VSX extension marketplace browsing and automatic update checks, and an optional Extension Host bridge based on the locked MIT-licensed Code OSS 1.150.0.
- **Automatic updates and release pipeline:**
  - Built-in update checks through GitHub Releases or a custom `update-manifest.json`, background automatic downloads, SHA-256 verification, ZipSlip-safe extraction, cross-volume atomic replacement, and application restart updates;
  - Manage gear badge, status-bar update progress indicator, Help menu **Check for Updates / Release Notes / About AwA Code** dialogs, and a complete set of `update.*` settings;
  - Cross-platform GitHub Actions CI (Ubuntu / macOS / Windows) and a six-platform Native AOT packaging and release pipeline (`win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`), with support for macOS Developer ID signing, Hardened Runtime, and Apple notarization.

### Release Assets

| Platform | File name |
| --- | --- |
| Windows x64 | `AwA.Code-0.1.0-win-x64.zip` |
| Windows ARM64 | `AwA.Code-0.1.0-win-arm64.zip` |
| macOS Apple Silicon | `AwA.Code-0.1.0-osx-arm64.zip` (includes the signed and notarized `AwA Code.app`) |
| macOS Intel | `AwA.Code-0.1.0-osx-x64.zip` (includes the signed and notarized `AwA Code.app`) |
| Linux x64 | `AwA.Code-0.1.0-linux-x64.tar.gz` |
| Linux ARM64 | `AwA.Code-0.1.0-linux-arm64.tar.gz` |
| Checksums and update manifest | `SHA256SUMS.txt`, `update-manifest.json` |
