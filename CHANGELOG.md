# Changelog

All notable changes to **AwA Code** (`AwAUI/AwA.Code`) are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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

### Fixed / 修复

- **Windows 首屏缩放**（[#1](https://github.com/AwAUI/AwA.Code/issues/1)）：首次绘制前按窗口实际 DPI 和客户区像素尺寸同步渲染目标，避免使用旧尺寸拉伸首帧。4K、150% 缩放场景仍待 Windows 实机确认。
- **资源管理器交互**（[#2](https://github.com/AwAUI/AwA.Code/issues/2)）：双击文件树空白处可直接输入新文件名；选中文件或文件夹后支持 F2 重命名、剪切、复制、粘贴及带确认的删除快捷键。
- **启动工作区恢复**（[#2](https://github.com/AwAUI/AwA.Code/issues/2)）：从安装目录无参数启动时不再把安装目录当作工作区，默认恢复上次打开且仍存在的工作区。`window.restoreWindows` 设为 `none` 时不恢复，显式路径和 `--new-window` 保持原有行为。
- **macOS 启动环境**：从 Finder 或 Spotlight 启动时读取登录 shell 的环境，改善 Node.js 等开发工具的发现，并避免误把文件系统根目录打开为工作区。

### Added / 新增

- **`awacode` 命令行入口**：新增命令面板中的安装和卸载入口，支持 `--help`、`--version`、`--goto`、`--diff`、`--new-window` 和 `--wait`。

### Changed / 变更

- 更新扩展市场布局和扩展详情页，并改善活动栏、工作台切换和 Git 图等界面的动效与显示。

## [v0.1.1] - 2026-12-15

补丁发布版本：新增各平台原生安装程序，完善独立 Extension Host 构建分发，并修复安装大型真实 Open VSX 扩展包时的 VSIX 安全上限误拦截问题。

### Fixed / 修复

- **扩展市场与 VSIX 安装上限**：提高默认 `VsixSecurityLimits`（`MaxEntryCount`: `5,000` -> `50,000`，`MaxArchiveBytes` 及 Open VSX `DefaultMaxPackageBytes`: `100 MiB` -> `512 MiB`，`MaxEntryUncompressedBytes`: `25 MiB` -> `256 MiB`，`MaxTotalUncompressedBytes`: `200 MiB` -> `2 GiB`，`MaxManifestBytes`: `2 MiB` -> `8 MiB`），修复安装包含大量图标或语言服务资源的真实扩展（如 `jakubkozera.csharp-dev-tools`、`muhammad-sammy.csharp`、`redhat.java`、`vmware.vscode-spring-boot` 等）时出现 `VSIX archive entry count exceeds limit (5000)` 或包体超限报错的问题。
- **应用内自动更新兼容性**：Windows 端就地自更新现会保留 Inno Setup 卸载元数据（`unins*`），并且更新客户端在匹配资产时自动排除 `.exe` / `.dmg` / `.deb` / `.rpm` 原生安装器，确保始终选择对应的压缩包作为应用内更新载荷。

### Added / 新增

- **全平台原生安装程序**：在保留便携/自动更新压缩包的基础上，为 6 大桌面目标新增原生安装器：
  - Windows (`win-x64` / `win-arm64`)：Inno Setup 用户级安装程序（安装至 `%LOCALAPPDATA%\Programs\AwA Code`，无需管理员权限且兼容应用内自更新）；
  - macOS (`osx-arm64` / `osx-x64`)：已签名并公证的 `.dmg` 镜像（拖拽 `AwA Code.app` 至 `Applications`）；
  - Linux (`linux-x64` / `linux-arm64`)：`.deb` 与 `.rpm` 系统安装包（安装至 `/opt/awa-code`、注册 `/usr/bin/awa-code` 与桌面入口）。
- **独立 Extension Host 自动构建集成**：支持 `--standalone` 独立复制运行时依赖（避免跨平台符号链接问题），并在本地 `dotnet build` / `dotnet publish` 时通过 MSBuild 增量目标自动打包同步至输出目录。

### Release Assets / 发布包说明

| 平台 | 原生安装包 | 便携 / 自动更新包 |
| --- | --- | --- |
| Windows x64 | `AwA.Code-Setup-0.1.1-win-x64.exe` | `AwA.Code-0.1.1-win-x64.zip` |
| Windows ARM64 | `AwA.Code-Setup-0.1.1-win-arm64.exe` | `AwA.Code-0.1.1-win-arm64.zip` |
| macOS Apple Silicon | `AwA.Code-0.1.1-osx-arm64.dmg` | `AwA.Code-0.1.1-osx-arm64.zip` |
| macOS Intel | `AwA.Code-0.1.1-osx-x64.dmg` | `AwA.Code-0.1.1-osx-x64.zip` |
| Linux x64 | `AwA.Code-0.1.1-linux-x64.deb`、`AwA.Code-0.1.1-linux-x64.rpm` | `AwA.Code-0.1.1-linux-x64.tar.gz` |
| Linux ARM64 | `AwA.Code-0.1.1-linux-arm64.deb`、`AwA.Code-0.1.1-linux-arm64.rpm` | `AwA.Code-0.1.1-linux-arm64.tar.gz` |
| 校验与更新清单 | `SHA256SUMS.txt`、`update-manifest.json` | — |

## [v0.1.0] - 2026-12-15

AwA Code 首个公开发布版本：基于 **.NET 11 / C# 15**、**AwAUI** 与 **AwA.Arc** 构建的跨平台原生桌面代码编辑器，全量通过 **Native AOT & Trimming 零警告** 校验。

### Highlights / 核心亮点

- **原生桌面工作台与多窗口**：自定义无边框窗口、顶部菜单栏、活动栏、侧边栏与辅助侧边栏、禅模式（Zen Mode）、居中布局、多窗口独立生命周期协调，以及完整内置配色主题与紧凑/默认/舒适布局密度。
- **编辑器与语言能力**：共享文档缓冲区与嵌套二分拆分布局、多光标/代码折叠/缩略图/代码片段/Emmet 展开、离线语法高亮与本地补全、完整 LSP 集成（诊断、悬停、补全、定义/实现/引用/重命名、代码操作、Inlay Hints、Signature Help、Call/Type Hierarchy 与 Peek View），以及 Markdown 实时侧边预览与图片/二进制文件预览。
- **工作区、配置与首次导入**：支持文件夹与 `.code-workspace` 多根工作区、原子保存与磁盘冲突检测、崩溃恢复（Hot Exit）、分层 JSONC 设置与可视化设置界面、键盘快捷键编辑器、工作区信任管理，以及首次启动一键从 VS Code / Cursor / Windsurf / Trae / Kiro / Antigravity 导入配置。
- **Git、任务、调试与终端**：内置真实 Git 集成（状态、暂存、逐块 Diff/Hunk 补丁、分支、Stash、提交历史、Blame、编辑器行内 Gutter Diff、Git Graph 提交图与合并冲突操作）；`tasks.json` 任务编排与问题匹配器；基于 DAP 的调试器（支持 `.NET netcoredbg`、`Python debugpy`、`Node.js`）；多会话集成终端（macOS/Linux 内核 PTY、Windows ConPTY）。
- **扩展系统**：支持本地 VSIX 生命周期管理（安全校验、信任授权、安装/升级/回滚/卸载）、Open VSX 扩展市场浏览与自动更新检查，以及基于锁定 MIT Code OSS 1.150.0 的可选 Extension Host 桥接。
- **自动更新与发布流水线**：
  - 内置 GitHub Releases / 自定义 `update-manifest.json` 更新检查与后台自动下载、SHA-256 校验、防 ZipSlip 安全解压、跨卷原子替换与重启应用更新；
  - 管理齿轮徽标、状态栏更新进度指示、帮助菜单“检查更新 / 发行说明 / 关于 AwA Code”弹窗及完整 `update.*` 设置项；
  - GitHub Actions 跨平台 CI（Ubuntu / macOS / Windows）与 6 平台 Native AOT 打包发布流水线（`win-x64`、`win-arm64`、`osx-arm64`、`osx-x64`、`linux-x64`、`linux-arm64`），支持 macOS Developer ID 签名、Hardened Runtime 与 Apple 公证。

### Release Assets / 发布包说明

| 平台 | 文件名 |
| --- | --- |
| Windows x64 | `AwA.Code-0.1.0-win-x64.zip` |
| Windows ARM64 | `AwA.Code-0.1.0-win-arm64.zip` |
| macOS Apple Silicon | `AwA.Code-0.1.0-osx-arm64.zip`（含已签名公证的 `AwA Code.app`） |
| macOS Intel | `AwA.Code-0.1.0-osx-x64.zip`（含已签名公证的 `AwA Code.app`） |
| Linux x64 | `AwA.Code-0.1.0-linux-x64.tar.gz` |
| Linux ARM64 | `AwA.Code-0.1.0-linux-arm64.tar.gz` |
| 校验与更新清单 | `SHA256SUMS.txt`、`update-manifest.json` |
