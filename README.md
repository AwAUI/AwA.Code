<p>
  <img src="assets/app-icon.png" alt="AwA.Code icon" width="72" height="72" />
</p>

# AwA.Code

**A native, work-in-progress desktop code editor built with .NET 11, AwAUI, and AwA.Arc.**

[简体中文](README.zh-CN.md)

AwA.Code is an attempt to recreate the practical VS Code workbench—editing, navigation, language services, Git, tasks, debugging, terminal, settings, and extensions—on a native .NET desktop stack instead of Electron. It uses AwAUI for the desktop shell, AwA.Arc editor/terminal components for the editing surface, and a locked MIT Code OSS extension host for carefully scoped VSIX compatibility.

> [!IMPORTANT]
> AwA.Code is under active development and is not a drop-in VS Code replacement. The current UI copy is primarily Simplified Chinese, most manual verification so far has been on macOS, and VS Code extension compatibility is explicitly evidence-scoped rather than ecosystem-wide.

## Highlights

### Workbench and editing

- VS Code-style workbench: custom window chrome, activity bar, Explorer, searchable sidebars, editor tabs, breadcrumbs, bottom panels (Problems, Output, References, Terminal, Debug Console), notification center, and a detailed status bar.
- Explorer provides workspace-bounded file/folder creation, inline rename, delete, cut/copy/paste, path copying, context menus, dirty-file protection, and a collapsible document outline section.
- Nested binary editor layout with horizontal/vertical splitting, drag-and-drop group operations, resizable sashes, equalize/maximize commands, bounded tree depth, and layout persistence.
- Shared document model across split views: one text buffer and undo history, independent caret, selection, scroll, folding, and view state.
- Arc editor actions including multi-cursor editing, folding, line/block comments, line move/copy/delete, sorting, whitespace trimming, find, minimap, word wrap, and indentation conversion.
- Offline language identification, Monarch-style syntax highlighting, and local completion for common languages including C#, TypeScript/JavaScript, Python, C/C++, Go, Rust, Java, Markdown, JSON/JSONC, HTML/CSS, YAML, shell, SQL, XML, Dockerfile, GraphQL, and Razor.
- Snippet catalog with VS Code-style precedence (user > workspace > extension > built-in), JSONC parsing, variable expansion, and a snippet insertion UI.
- Status-bar pickers cover go-to-line, indentation selection/conversion/detection, encoding reopen/save, end-of-line conversion, and language mode; LSP-backed inlay hints and dual-engine signature help integrate with the editor surface.

### Workspace, files, and recovery

- Opens a folder workspace, a `.code-workspace` workspace file, or a single file; opening an ordinary file also uses its parent directory as the workspace. Multi-root workspace files participate in layered configuration resolution.
- Atomic text save pipeline with disk-fingerprint conflict detection. Dirty files are never silently overwritten by external changes.
- Hot-exit style recovery: layout snapshots and dirty drafts are stored in generational atomic records under the user profile, never inside the workspace.
- Layered settings resolution across defaults, user/workspace/folder JSONC files, language overrides, and programmatic session/policy layers, with schema validation, diagnostics, hot reload, settings UI, and direct JSON editing.
- VS Code-style `keybindings.json`, removal rules, chords, conflict detection, hot reload, and a visual keyboard-shortcuts editor.
- Workspace Trust is persisted independently from extension trust and gates process-executing features.
- Quick Open supports files, `file:line:column`, `:line`, `@` document symbols, `#` workspace symbols, and `>` commands.
- Workspace full-text search and cross-file replace support case/whole-word/regex modes, include/exclude globs, ignore files, dirty-buffer overlays, truncation reporting, preview, cancellation, and single undo for applied replace transactions.

### Language services

- LSP integration with per-document lifecycle deduplication: split views do not duplicate `didOpen`, and `didClose` waits for the last view.
- Implemented language-feature paths include diagnostics, hover, completion, document/workspace symbols, definition, declaration, type definition, implementation, references, rename, formatting, code actions, inlay hints, signature help, metadata-as-source support for suitable C# servers, and workspace-edit coordination.
- Problems panel groups diagnostics by file and supports text/severity/current-file filters plus `F8` / `Shift+F8` navigation.
- Built-in server presets cover TypeScript/JavaScript, Python (Pyright/BasedPyright), C# (Roslyn or csharp-ls), and C/C++ (clangd), but servers are never auto-discovered or auto-executed from a repository.
- Language-server configuration is security-sensitive and user-layer only. See [Language server configuration](#language-server-configuration).

### Git, tasks, debugging, and terminal

- Real Git integration powered by the `git` executable: status, staged/unstaged/merge-conflict groups, diffs against HEAD/index/commits, staging, discard, commit, branches, stash, fetch/pull/push, amend, undo-last-commit, file history/timeline, blame, editor gutter change markers, and merge-conflict actions.
- VS Code-style `tasks.json` loading, DAG dependency planning, parallel/sequential execution, problem matchers, background readiness patterns, output streaming, cancellation, process-tree cleanup, and workspace-trust enforcement.
- Debug Adapter Protocol client with `launch.json`, compounds, conditional/hit-count/logpoint breakpoints, variables, watch expressions, call stack, debug console/REPL, inline values, stepping toolbar, and pre-launch task integration.
- Built-in debug configuration scaffolding and adapter resolution for .NET (`coreclr` through Samsung netcoredbg), Python (`debugpy`), and Node.js; explicit `adapterCommand` / `adapterArgs` configurations are also supported.
- Integrated multi-session terminal using AwA.Arc.Terminal. macOS/Linux use a kernel PTY; unsupported platforms explicitly fall back to a non-PTY pipe session. Hiding the panel does not terminate sessions.

### Extensions

- Local VSIX lifecycle: inspect, install, upgrade with rollback retention, enable/disable, uninstall, dependency/conflict detection, corrupted-state recovery, and profile isolation.
- Open VSX Registry browsing, search, details/README inspection, target-platform selection, size-bounded download with SHA-256 verification when the registry exposes checksum metadata, install/upgrade, and update checks. The Microsoft Visual Studio Marketplace is not used.
- VSIX archives are validated for traversal, links/special entries, duplicate paths, size/count/depth limits, manifest consistency, engine range, target platform, and entry-point boundaries.
- Extensions install disabled by default. Executing extension code requires explicit trust bound to the extension ID, package SHA-256, and resolved entry directory.
- The extension host builder bundles MIT Code OSS 1.150.0 sources at locked commit `c1c08d4bc39acf595a956a93846b9cd257d466af`, verifies upstream file hashes, adapts desktop webview resource URLs at bundle time, and connects them to AwA.Code through a TypeScript RPC compatibility bridge using protocol v2.
- Negotiated bridge capabilities currently include command lifecycle events, document/editor deltas, reverse workspace/editor edits, `showTextDocument`, cancellation, QuickPick/InputBox/quick-input sessions, layered configuration, status bar entries, tree views, messages, progress, and output channels.

## Current compatibility status

Local Node extensions in trusted workspaces can use experimental WebviewPanel and WebviewView support. Editor tabs and sidebars use the system webview with scoped local resources, two-way messaging, page state and basic theme variables.

On macOS arm64, the unmodified Claude Code extension (`anthropic.claude-code@2.1.347`) was tested with an existing sign-in. The test opened Sessions, exchanged a live chat message, reviewed proposed edits in the native diff editor and invoked the extension's reject and accept commands. Rejection left the file unchanged; acceptance wrote the edit to disk. First-time sign-in and other platforms have not been verified.

The extension system is real but deliberately narrow. It is **not** correct to infer broad VS Code ecosystem compatibility from the presence of a host or an Extensions view.

Scope-limited local verification evidence covers same-VSIX comparisons for selected packages such as `Tyriar.sort-lines@1.12.0`, `wmaurer.change-case@1.0.0`, `thangckt.align-regex@1.0.7`, `dani84bs.quickfire@0.0.3`, plus declarative package lifecycle scenarios. Those tests exercise specific commands and UI paths only; they do not certify every command in those extensions, physical OS-level input on a native window, or any other extension.

Currently unimplemented, incomplete, or not broadly verified areas include:

- Browser/worker-only extension entry points, remote extension hosts, webview restoration across restarts and port mapping, notebooks, authentication, chat/language-model APIs, and proposed APIs.
- Native Node-API/ABI extension modules across all platform triples.
- The full `vscode` API surface, all built-in extension exports, and all command/menu/configuration contribution types.
- Pixel-perfect visual parity with VS Code across operating systems, DPIs, input methods, and window managers.
- Production hardening for multi-window concurrency and every OS-specific terminal/debugger edge case.

## Requirements

### Required for the editor itself

- .NET 11 SDK.

`AwAUI.*` (`0.2.22`) and `AwAUI.Arc.*` (`0.1.11`) dependencies are referenced as NuGet packages and restored automatically. Sibling `AwAUI` or `AwA.Arc` checkouts are not required for the normal application or default tests.

### Required for the optional extension-host bundle

- Git (to sparse-fetch the locked Code OSS sources on first build).
- npm and Node.js. Node 24 is the validated host runtime line; other versions are not treated as compatibility evidence.
- Network access for the first upstream/dependency fetch, unless a verified cache already exists and `--offline` is used.

## Quick start

From the repository root:

```sh
dotnet restore AwA.Code.slnx
dotnet run --project src/AwA.Code.Desktop -- "$PWD"
```

Open a file directly and use its parent directory as the workspace:

```sh
dotnet run --project src/AwA.Code.Desktop -- /absolute/path/to/file.cs
```

Use software rendering if GPU initialization is problematic:

```sh
dotnet run --project src/AwA.Code.Desktop -- --software "$PWD"
```

On Linux, Wayland sessions prefer GTK when available so extensions can use WebKitGTK. To test a native backend, start a new process with `AWAUI_LINUX_BACKEND=wayland` or `AWAUI_LINUX_BACKEND=x11`. X11 requires a working `DISPLAY`. With AwAUI 0.2.26, native Wayland does not support embedded WebViews. Leave the variable unset if you need those extensions.

### Shell CLI (`awacode`)

The Windows and Linux installers register **`awacode`** automatically. On macOS, move the app to Applications and open it once to register the command in `~/.local/bin`. This needs no administrator privileges and does not replace existing commands or edit shell configuration. If that directory is not already on your `PATH`, add `export PATH="$HOME/.local/bin:$PATH"` to your shell configuration (for example, `~/.zshrc`) and open a new terminal.

For portable builds or to register it again, use Command Palette → `Shell Command: Install 'awacode' command in PATH`.

```sh
awacode .                         # Open current directory
awacode src/Program.cs            # Open file (and its parent workspace)
awacode -g src/Program.cs:42:10   # Open file at line 42, column 10
awacode --diff old.txt new.txt    # Compare two files
awacode --version                 # Print version info
```

### Command-line options

| Option | Environment variable | Effect |
| --- | --- | --- |
| positional path(s) | — | File(s), folder, or `.code-workspace` file to open. An ordinary file also selects its parent folder as the workspace. |
| `-g`, `--goto <file[:line[:col]]>` | — | Open a file at the specified 1-based line and optional column. |
| `-d`, `--diff <file1> <file2>` | — | Open a side-by-side diff comparing two files. |
| `-n`, `--new-window` | — | Open a clean empty window when no path is passed. |
| `-w`, `--wait` | — | Wait for the window to close before returning to the shell. |
| `-v`, `--version` / `-h`, `--help` | — | Print version or CLI usage and exit immediately. |
| `--software` | — | Use software rendering instead of GPU rendering. |
| `--native-frame` / `--custom-frame` | `AWACODE_NATIVE_FRAME` | Use the OS window frame or AwA.Code's custom frame. |
| `--profile <dir>` / `--user-data-dir <dir>` | `AWACODE_PROFILE_DIR` | Store settings, keybindings, trust, extensions, and recovery data in a specific profile. |
| `--ext-host-dir <dir>` | `AWACODE_EXTHOST_DIR` | Load a prebuilt extension-host bundle from a specific directory. |
| `--no-ext-host` | `AWACODE_DISABLE_EXTHOST` | Disable external extension-host startup while keeping editing available. |
| `--view <id>` | `AWACODE_INITIAL_VIEW` | Select the initial sidebar view. |
| `--node <path>` | `AWACODE_NODE_EXECUTABLE` | Choose the Node executable used for extension-host processes. |
| `--trust-workspace` | `AWACODE_TRUST_WORKSPACE` | Mark the launched workspace trusted explicitly. |
| `--no-trust-prompt` | `AWACODE_DISABLE_TRUST_PROMPT` | Suppress the startup Workspace Trust prompt. |

## Build and test

```sh
dotnet build AwA.Code.slnx
dotnet test AwA.Code.slnx
```

The solution contains the core library, desktop application, and xUnit test project. Tests use a headless AwAUI/Arc host and cover domain services as well as mounted-workbench interactions. The suite contains hundreds of facts/theories across documents, layout, recovery, search, commands, configuration, extensions, Git, terminal, tasks, debugging, language features, and shell integration.

Some extension-host integration cases require a real prebuilt host. To require those tests explicitly after building the bundle:

```sh
AWACODE_RUN_REAL_HOST_TESTS=1 dotnet test AwA.Code.slnx
```

The local `design/` directory is intentionally ignored by git. When present it may contain architecture notes, prototypes, compatibility evidence, and additional verification projects; it is not required to build or run the production solution and should not be read as a compatibility guarantee.

## Build the extension host

The TypeScript bridge and locked Code OSS host are built outside the .NET solution:

```sh
node src/AwA.Code.ExtensionHost/build.mjs
```

By default the builder reuses or creates a verified cache below the system temporary directory and writes `bridge.mjs`, `extHostProcess.mjs`, `manifest.json`, the Code OSS license, and third-party notices to its `dist` directory. `ExtensionHostLocator` automatically probes that default cache.

For a custom output directory:

```sh
node src/AwA.Code.ExtensionHost/build.mjs --out "$PWD/artifacts/extension-host"
dotnet run --project src/AwA.Code.Desktop -- --ext-host-dir "$PWD/artifacts/extension-host" "$PWD"
```

Use `--offline` only when the verified cache already exists. The output is intended for the machine that built it; runtime dependencies may be linked into the local cache rather than copied as a portable installation tree.

## Language server configuration

Language server processes are governed by strict policy:

- Definitions are accepted only in user-level settings or managed policy, not in workspace/folder settings.
- `command` must be an absolute executable path outside the workspace; bare PATH names, shell executables, traversal segments, and workspace-resident executables are rejected.
- Arguments must be an explicit string array; no shell interpolation is used.
- `allowedRoots` is required, and the workspace must also be trusted.
- Risky environment variables such as loader/profiler/injection hooks are rejected.

Example user `settings.json` inside the selected AwA.Code profile:

```jsonc
{
  "awacode.languageServers": [
    {
      "id": "typescript",
      "languages": ["typescript", "typescriptreact", "javascript", "javascriptreact"],
      "command": "/opt/homebrew/bin/typescript-language-server",
      "args": ["--stdio"],
      "allowedRoots": ["/Users/you/code"]
    },
    {
      "id": "clangd",
      "languages": ["c", "cpp"],
      "command": "/Applications/Xcode.app/Contents/Developer/Toolchains/XcodeDefault.xctoolchain/usr/bin/clangd",
      "args": ["--background-index=false"],
      "allowedRoots": ["/Users/you/code"]
    }
  ],
  "awacode.csharp.server.backend": "auto"
}
```

Adjust paths for your machine. Built-in preset metadata exists for TypeScript/JavaScript, Python, C#, and C/C++, but presets do not bypass the command/trust policy.

## Text file scope and conflict behavior

AwA.Code currently reads and writes local text files up to **4 MiB**. Supported encodings are UTF-8 with or without BOM, and UTF-16 LE/BE with BOM. The editor normalizes text to LF in memory while preserving the original LF/CRLF save convention unless the user explicitly changes line endings.

The loader deliberately rejects or reports:

- UTF-32 files.
- Binary/NUL-containing files.
- Mixed line endings and CR-only files.
- Reparse-point/symlink file paths.
- Files larger than 4 MiB.

Saving writes a temporary file, flushes it, revalidates the disk fingerprint against the originally loaded baseline, preserves Unix permissions where supported, and then replaces the target. If the disk fingerprint changed, the save fails instead of overwriting. Dirty external changes require manual comparison/resolution; there is no automatic merge or silent force-overwrite.

## Default shortcuts

`Primary` means `Cmd` on macOS and `Ctrl` on Windows/Linux. These are defaults; user keybindings and extension contributions can replace or remove them.

| Shortcut | Action |
| --- | --- |
| `F1` or `Primary+Shift+P` | Command palette |
| `Primary+P` | Quick Open files |
| `Primary+G` | Go to line/column |
| `Primary+Shift+O` | Go to document symbol |
| `Primary+T` | Go to workspace symbol |
| `Primary+O` | Open file |
| `Ctrl+R` | Open recent files/workspaces |
| `Primary+S` | Save |
| `Primary+W` | Close editor |
| `Primary+,` | Open settings |
| `Primary+K Primary+S` | Open keyboard shortcuts |
| `Primary+B` | Toggle primary sidebar |
| `Primary+J` | Toggle bottom panel |
| `Primary+Shift+M` | Open problems panel |
| ``Ctrl+` `` / ``Ctrl+Shift+` `` | Toggle/create terminal |
| `Primary+Shift+F` / `Primary+Shift+H` | Search / replace in files |
| `Primary+\` | Split editor right |
| `Primary+1` / `Primary+2` | Focus first/second editor group |
| `F2` | Rename symbol |
| `F12` / `Alt+F12` | Go to / peek definition |
| `Primary+F12` | Go to implementation |
| `Shift+F12` | Go to references |
| `F8` / `Shift+F8` | Next/previous problem |
| `Primary+.` | Quick fix |
| `Primary+Shift+Space` | Parameter hints |
| `Primary+K Primary+I` | Show hover |
| `Shift+Alt+F` | Format document |
| `Primary+Shift+B` | Run build task |
| `F5` / `F6` / `Shift+F5` / `Primary+Shift+F5` | Start-continue / pause / stop / restart debugging |
| `F10` / `F11` / `Shift+F11` | Step over / into / out |

## Repository layout

```text
├── assets/                         # Application icon and brand images
├── src/
│   ├── AwA.Code.Core/              # UI-free domain services and contracts
│   │   ├── Commands/               # Command, menu, context-key, keybinding platforms
│   │   ├── Configuration/          # JSONC schema, layered settings, trust store
│   │   ├── Debug/                  # DAP client, sessions, launch scaffolding
│   │   ├── Editing/                # UTF-16 coordinate and workspace-edit transactions
│   │   ├── Extensions/             # VSIX, Open VSX, lifecycle and compatibility logic
│   │   ├── Foundation/             # Scopes, lifetime, diagnostics, memory, recents
│   │   ├── Git/                    # Git domain services and porcelain parsers
│   │   ├── LanguageServices/       # LSP configuration, lifecycle, diagnostics
│   │   ├── Languages/              # Language registry and local completion
│   │   ├── Layout/                 # Nested editor layout tree and size solver
│   │   ├── Recovery/               # Layout and hot-exit draft persistence
│   │   ├── Search/                 # Workspace search/replace engine
│   │   ├── Snippets/               # VS Code snippet catalog and expansion
│   │   ├── Tasks/                  # VS Code task model, graph planner, runner
│   │   └── Terminal/               # PTY/pipe terminal sessions
│   ├── AwA.Code.Desktop/           # AwAUI application, workbench, views, shell integration
│   └── AwA.Code.ExtensionHost/     # Locked Code OSS host builder and TypeScript RPC bridge
├── tests/AwA.Code.Tests/           # xUnit domain and mounted-workbench tests
├── AwA.Code.slnx                   # .NET solution
└── design/                         # Optional local evidence/prototypes; ignored by git
```

`AwA.Code.Core` intentionally has no AwAUI dependency. `AwA.Code.Desktop` composes platform adapters, views, commands, and feature lifecycle. `AwA.Code.ExtensionHost` is not a .NET project; it is a Node/TypeScript build tool and runtime bridge.

## Security model notes

- Workspace Trust and extension trust are separate decisions and separate stores.
- Installing a VSIX never means activating it. Hash/path-bound trust is required before third-party code executes.
- Tasks, debugging, language servers, and extensions are process-executing surfaces gated or validated according to workspace trust and user-layer policy. Terminals are explicit process-execution surfaces with platform-specific PTY/pipe behavior.
- Open VSX downloads are size-bounded; when registry checksum metadata is available, SHA-256 mismatch aborts before installation.
- Diagnostics are expected to sanitize paths and avoid logging document contents or secret input values.

## Contributing

There is no separate contribution guide yet. Before submitting changes:

1. Keep `Core` free of AwAUI/Desktop dependencies.
2. Route workbench actions through stable command IDs and explicit lifetimes rather than ad-hoc UI event duplication.
3. Preserve document/version semantics across split views, asynchronous callbacks, extension edits, and save conflicts.
4. Add or update xUnit coverage for both pure domain behavior and mounted-workbench behavior where applicable.
5. Run `dotnet build AwA.Code.slnx` and `dotnet test AwA.Code.slnx`.
6. Do not claim extension compatibility beyond a fixed, reproducible VSIX/version/API/test matrix.

## License

No root license file has been added yet. The extension-host builder copies the MIT Code OSS license and third-party notices for the upstream host artifacts it builds, but that does not by itself specify the license of AwA.Code's own source code.
