<p>
  <img src="assets/app-icon.png" alt="AwA.Code 图标" width="72" height="72" />
</p>

# AwA.Code

**使用 .NET 11、AwAUI 与 AwA.Arc 构建的原生桌面代码编辑器（仍在积极开发中）。**

[English](README.md)

AwA.Code 试图在原生 .NET 桌面技术栈上重现 VS Code 的实用工作台：编辑、导航、语言服务、Git、任务、调试、终端、设置与扩展，而不是照搬 Electron 架构。桌面壳层使用 AwAUI，编辑与终端表面使用 AwA.Arc 组件，VSIX 兼容能力则通过锁定版本的 MIT Code OSS 扩展宿主实现。

> [!IMPORTANT]
> AwA.Code 仍在快速变化，不能被当作 VS Code 的直接替代品。当前界面文案以简体中文为主，实机验证目前偏重 macOS 环境；VS Code 扩展兼容性只适用于已记录证据的固定范围，不能推及整个插件生态。

## 功能概览

### 工作台与编辑

- VS Code 风格工作台：自定义窗口边框、活动栏、资源管理器、可搜索侧栏、编辑器标签、面包屑、底部面板（问题、输出、引用、终端、调试控制台）、通知中心与详细信息状态栏。
- 资源管理器提供工作区边界内的文件/文件夹新建、行内重命名、删除、剪切/复制/粘贴、路径复制、上下文菜单、脏文件保护，以及可折叠的文档大纲区。
- 嵌套二叉编辑器布局：支持水平/垂直拆分、拖放分组、可调分隔条、等分/最大化命令、有界树深度与布局持久化。
- 分屏视图共享文档模型：同一文本缓冲与撤销历史，光标、选区、滚动、折叠和视图状态相互独立。
- Arc 编辑动作：多光标、折叠、行/块注释、移动/复制/删除行、排序、裁剪尾随空格、查找、缩略图、自动换行与缩进转换。
- 离线语言识别、Monarch 风格高亮与本地补全，覆盖 C#、TypeScript/JavaScript、Python、C/C++、Go、Rust、Java、Markdown、JSON/JSONC、HTML/CSS、YAML、Shell、SQL、XML、Dockerfile、GraphQL、Razor 等常见语言。
- 代码片段目录遵循 VS Code 优先级（用户 > 工作区 > 扩展 > 内置），支持 JSONC、变量展开与片段插入 UI。
- 状态栏选择器覆盖转到行、缩进选择/转换/检测、按编码重新打开/保存、行尾转换与语言模式；LSP 内联提示和 LSP/本地双引擎参数提示会接入编辑表面。

### 工作区、文件与恢复

- 可打开文件夹工作区、`.code-workspace` 工作区文件或单个文件；打开普通文件时会把所在目录作为工作区。多根工作区文件会参与分层配置解析。
- 原子文本保存管线带磁盘指纹冲突检测；外部修改不会静默覆盖脏文件。
- 热退出式恢复：布局快照与脏草稿以原子代际记录存放在用户 profile 中，绝不写入工作区。
- 分层设置解析覆盖默认值、用户/工作区/文件夹 JSONC 文件、语言覆盖，以及程序化会话/策略层；带架构校验、诊断、热更新、设置 UI 与直接 JSON 编辑。
- VS Code 风格 `keybindings.json`：支持移除规则、组合键、冲突检测、热更新和可视化键盘快捷键编辑器。
- Workspace Trust 与扩展信任相互独立并分别持久化；会执行进程的功能受工作区信任约束。
- Quick Open 支持文件、`文件:行:列`、`:行号`、`@` 文档符号、`#` 工作区符号与 `>` 命令。
- 工作区全文搜索与跨文件替换支持大小写、全字、正则、包含/排除 glob、ignore 文件、脏缓冲覆盖、截断报告、预览、取消，以及已应用替换事务的单步撤销。

### 语言服务

- LSP 文档生命周期去重：分屏不会重复发送 `didOpen`，只有最后一个视图关闭后才发送 `didClose`。
- 已接入的语言能力包括诊断、悬停、补全、文档/工作区符号、定义、声明、类型定义、实现、引用、重命名、格式化、代码操作、内联提示、参数提示、适配 C# 服务器的 metadata-as-source，以及跨文件工作区编辑协调。
- 问题面板按文件分组，支持文本、严重级别、当前文件筛选，以及 `F8` / `Shift+F8` 跳转。
- 内置服务器预设覆盖 TypeScript/JavaScript、Python（Pyright/BasedPyright）、C#（Roslyn 或 csharp-ls）与 C/C++（clangd），但服务器不会从仓库自动发现或自动执行。
- 语言服务器配置属于安全敏感配置，只能来自用户层。见[语言服务器配置](#语言服务器配置)。

### Git、任务、调试与终端

- 通过 `git` 可执行文件实现真实 Git 集成：状态、暂存/更改/合并冲突分组、与 HEAD/索引/提交对比、暂存、丢弃、提交、分支、储藏（stash）、fetch/pull/push、修正提交（amend）、撤销上次提交、文件历史/时间线、blame、编辑器 gutter 修改标记与合并冲突操作。
- VS Code 风格的 `tasks.json`：DAG 依赖规划、并行/顺序执行、problem matcher、后台就绪模式、输出流、取消、进程树清理与 Workspace Trust 强制检查。
- Debug Adapter Protocol 客户端：支持 `launch.json`、compound、条件/命中次数/日志点断点、变量、监视表达式、调用栈、调试控制台/REPL、内联值、单步工具栏与 preLaunchTask。
- 内置调试配置脚手架与适配器解析，覆盖 .NET（通过 Samsung netcoredbg 的 `coreclr`）、Python（`debugpy`）与 Node.js；也支持显式 `adapterCommand` / `adapterArgs`。
- 基于 AwA.Arc.Terminal 的多会话集成终端。macOS/Linux 使用内核 PTY；不支持的平台明确降级为非 PTY pipe 会话。隐藏面板不会终止终端进程。

### 扩展

- 本地 VSIX 生命周期：检查、安装、带回滚保留的升级、启用/禁用、卸载、依赖/冲突检测、损坏状态恢复与 profile 隔离。
- Open VSX Registry 浏览、搜索、详情/README 查看、目标平台选择、有大小上限的下载（注册表提供校验元数据时执行 SHA-256 校验）、安装/升级与更新检查；不使用 Microsoft Visual Studio Marketplace。
- VSIX 包会校验路径穿越、链接/特殊条目、重复路径、大小/数量/深度限制、清单一致性、引擎范围、目标平台与入口边界。
- 扩展默认以禁用状态安装。执行扩展代码前必须显式信任，并且信任绑定扩展 ID、包 SHA-256 与解析后的入口目录。
- 扩展宿主构建器使用锁定提交 `c1c08d4bc39acf595a956a93846b9cd257d466af` 的 MIT Code OSS 1.150.0 源码，核验上游文件哈希，打包时适配桌面 Webview 资源地址，并通过 TypeScript RPC 兼容桥（协议 v2）连接 AwA.Code。
- 桥当前协商的能力包括命令生命周期事件、文档/编辑器增量、反向工作区/编辑器编辑、`showTextDocument`、取消、QuickPick/InputBox/quick-input 会话、分层配置、状态栏条目、树视图、消息、进度与输出通道。

## 当前兼容状态

扩展系统是真实存在的，但边界刻意保持很窄。**不能**因为存在扩展宿主或扩展视图，就推断 AwA.Code 已广泛兼容 VS Code 插件生态。

本地范围限定验证证据覆盖了若干同包 VSIX 对照，例如 `Tyriar.sort-lines@1.12.0`、`wmaurer.change-case@1.0.0`、`thangckt.align-regex@1.0.7`、`dani84bs.quickfire@0.0.3`，以及声明式包生命周期场景。这些测试只验证固定命令与 UI 路径；不证明这些扩展的全部命令、原生窗口中的物理操作系统输入，或任何其他扩展也可通过。

受信任工作区内的本地 Node 扩展可使用实验性的 WebviewPanel 和 WebviewView。编辑器标签页和侧栏通过系统 WebView 加载扩展资源，支持双向消息、页面状态和基础主题变量。仅按扩展授予的本地资源目录提供文件。

已在 macOS arm64 上使用现有登录状态和原版 Claude Code 扩展（`anthropic.claude-code@2.1.347`）验证会话列表、真实对话和原生 Diff 审阅。调用扩展的拒绝命令后文件保持原样，调用接受命令后修改写入磁盘。首次登录和其他操作系统尚未验证。

目前未实现、不完整或未广泛验证的范围包括：

- 仅 Browser/Worker 入口的扩展、远程扩展宿主、Webview 跨重启恢复与端口映射、Notebook、认证、聊天/语言模型 API 与 proposed API。
- 各平台三元组上的原生 Node-API/ABI 扩展模块。
- 完整 `vscode` API 面、所有内置扩展导出，以及所有命令/菜单/配置贡献类型。
- 跨操作系统、DPI、输入法与窗口管理器的逐像素 VS Code 视觉一致性。
- 多窗口并发，以及所有操作系统特定终端/调试边界情况的生产级加固。

## 环境要求

### 编辑器本体

- .NET 11 SDK。
- 与本仓库同级放置 AwAUI 源码仓库：

```text
code/
├── AwA.Code/
└── AwAUI/
```

`src/AwA.Code.Desktop/AwA.Code.Desktop.csproj` 默认把 `AwAUIRoot` 设为 `../../../AwAUI/`。如果 AwAUI 位于其他路径，请在 `dotnet` 命令中传入 `-p:AwAUIRoot=/absolute/path/to/AwAUI/`。

AwA.Arc 编辑器、主题与终端组件通过 NuGet `AwAUI.Arc.*` 包引用（当前为 `0.1.6`）。正常运行应用和默认测试不需要同级 `AwA.Arc` 源码目录。

### 可选扩展宿主包

- Git：首次构建时稀疏拉取锁定的 Code OSS 源码。
- npm 与 Node.js。Node 24 是当前验证过的宿主运行时线；其他版本不作为兼容证据。
- 首次拉取上游源码/依赖需要网络；若已有验证缓存，可使用 `--offline`。

## 快速开始

在仓库根目录执行：

```sh
dotnet restore AwA.Code.slnx
dotnet run --project src/AwA.Code.Desktop -- "$PWD"
```

直接打开文件，并把所在目录作为工作区：

```sh
dotnet run --project src/AwA.Code.Desktop -- /absolute/path/to/file.cs
```

GPU 初始化有问题时使用软件渲染：

```sh
dotnet run --project src/AwA.Code.Desktop -- --software "$PWD"
```

### 终端快捷命令（`awacode`）

Windows 和 Linux 的安装包会自动注册 **`awacode`**。macOS 上，把应用拖进「应用程序」后，首次启动会尝试把命令链接到 `~/.local/bin`，不需要管理员权限，也不会覆盖已有命令或改写 shell 配置。如果终端尚未将该目录加入 `PATH`，请在 shell 配置中添加 `export PATH="$HOME/.local/bin:$PATH"`（zsh 可用 `~/.zshrc`），然后打开新终端。

绿色压缩包或需要重新注册时，可在命令面板执行 `Shell 命令: 在 PATH 中安装 'awacode' 命令`。

```sh
awacode .                         # 打开当前目录
awacode src/Program.cs            # 打开文件（并以其父目录作为工作区）
awacode -g src/Program.cs:42:10   # 打开文件并跳转到第 42 行第 10 列
awacode --diff old.txt new.txt    # 对比两个文件差异
awacode --version                 # 查看版本信息
```

### 命令行参数

| 参数 | 环境变量 | 作用 |
| --- | --- | --- |
| 位置路径 | — | 要打开的一个或多个文件、文件夹或 `.code-workspace` 文件。打开普通文件时会使用其父目录作为工作区。 |
| `-g`, `--goto <file[:line[:col]]>` | — | 打开文件并跳转到指定行号（及可选列号，1-based）。 |
| `-d`, `--diff <file1> <file2>` | — | 并排对比两个文件的差异。 |
| `-n`, `--new-window` | — | 未传入路径时直接打开空白窗口。 |
| `-w`, `--wait` | — | 阻塞等待窗口关闭后再返回终端。 |
| `-v`, `--version` / `-h`, `--help` | — | 打印版本或帮助信息并立即退出。 |
| `--software` | — | 使用软件渲染而不是 GPU 渲染。 |
| `--native-frame` / `--custom-frame` | `AWACODE_NATIVE_FRAME` | 使用系统窗口边框或 AwA.Code 自定义边框。 |
| `--profile <dir>` / `--user-data-dir <dir>` | `AWACODE_PROFILE_DIR` | 指定存放设置、快捷键、信任、扩展与恢复数据的 profile。 |
| `--ext-host-dir <dir>` | `AWACODE_EXTHOST_DIR` | 从指定目录加载已构建的扩展宿主包。 |
| `--no-ext-host` | `AWACODE_DISABLE_EXTHOST` | 禁用外部扩展宿主启动，但保持编辑功能可用。 |
| `--view <id>` | `AWACODE_INITIAL_VIEW` | 指定初始侧栏视图。 |
| `--node <path>` | `AWACODE_NODE_EXECUTABLE` | 指定运行扩展宿主的 Node 可执行文件。 |
| `--trust-workspace` | `AWACODE_TRUST_WORKSPACE` | 显式信任本次启动的工作区。 |
| `--no-trust-prompt` | `AWACODE_DISABLE_TRUST_PROMPT` | 禁止启动时的 Workspace Trust 弹窗。 |

## 构建与测试

```sh
dotnet build AwA.Code.slnx
dotnet test AwA.Code.slnx
```

解决方案包含核心库、桌面应用与 xUnit 测试工程。测试使用 headless AwAUI/Arc 宿主，既覆盖纯领域服务，也覆盖挂载后的工作台交互。测试范围包括文档、布局、恢复、搜索、命令、配置、扩展、Git、终端、任务、调试、语言功能与壳层集成，包含数百个 fact/theory。

部分扩展宿主集成用例需要真实预构建宿主。构建宿主后可显式要求运行：

```sh
AWACODE_RUN_REAL_HOST_TESTS=1 dotnet test AwA.Code.slnx
```

本地 `design/` 目录被 git 有意忽略。它若存在，可能包含架构笔记、原型、兼容证据与额外验证工程；构建或运行正式解决方案并不需要它，也不应把它当作兼容性承诺。

## 构建扩展宿主

TypeScript 桥与锁定版 Code OSS 宿主不属于 .NET 解决方案，需要单独构建：

```sh
node src/AwA.Code.ExtensionHost/build.mjs
```

默认情况下，构建器会复用或创建系统临时目录下的已验证缓存，并在其 `dist` 目录写入 `bridge.mjs`、`extHostProcess.mjs`、`manifest.json`、Code OSS 许可证与第三方声明。`ExtensionHostLocator` 会自动探测该默认缓存。

使用自定义输出目录：

```sh
node src/AwA.Code.ExtensionHost/build.mjs --out "$PWD/artifacts/extension-host"
dotnet run --project src/AwA.Code.Desktop -- --ext-host-dir "$PWD/artifacts/extension-host" "$PWD"
```

只有在已验证缓存存在时才使用 `--offline`。输出面向构建它的本机；运行时依赖可能以链接形式指向本地缓存，而不是复制为可移植安装树。

## 语言服务器配置

语言服务器进程受严格策略约束：

- 定义只接受用户级设置或托管策略，工作区/文件夹设置不能定义或覆盖服务器命令。
- `command` 必须是工作区外的绝对可执行路径；裸 PATH 名称、shell、路径穿越段与工作区内可执行文件都会被拒绝。
- 参数必须是显式字符串数组，不经过 shell 插值。
- `allowedRoots` 必填，并且工作区本身还必须被信任。
- loader/profiler/injection hook 等高风险环境变量会被拒绝。

所选 AwA.Code profile 中用户 `settings.json` 示例：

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

请按本机实际路径调整。内置预设元数据覆盖 TypeScript/JavaScript、Python、C# 与 C/C++，但预设不会绕过命令与信任策略。

## 文本文件范围与冲突行为

AwA.Code 当前读写不超过 **4 MiB** 的本地文本文件。支持编码为带或不带 BOM 的 UTF-8，以及带 BOM 的 UTF-16 LE/BE。编辑器内存中统一使用 LF，但默认保留原文件的 LF/CRLF 保存约定，除非用户显式更改行尾。

加载器会有意拒绝或报告：

- UTF-32 文件。
- 含 NUL 的二进制文件。
- 混合行尾或仅 CR 行尾文件。
- 重解析点（reparse point）/符号链接路径。
- 超过 4 MiB 的文件。

保存时会写入临时文件、刷盘、按最初加载基线重新校验磁盘指纹、尽可能保留 Unix 权限，然后替换目标文件。如果磁盘指纹已变化，保存会失败而不会覆盖。脏文件遇到外部修改时需要手动比较/解决；没有自动合并，也没有静默强制覆盖。

## 默认快捷键

`Primary` 在 macOS 上表示 `Cmd`，在 Windows/Linux 上表示 `Ctrl`。以下只是默认值；用户键位和扩展贡献可以替换或移除它们。

| 快捷键 | 操作 |
| --- | --- |
| `F1` 或 `Primary+Shift+P` | 命令面板 |
| `Primary+P` | 快速打开文件 |
| `Primary+G` | 转到行/列 |
| `Primary+Shift+O` | 转到文档符号 |
| `Primary+T` | 转到工作区符号 |
| `Primary+O` | 打开文件 |
| `Ctrl+R` | 打开最近的文件/工作区 |
| `Primary+S` | 保存 |
| `Primary+W` | 关闭编辑器 |
| `Primary+,` | 打开设置 |
| `Primary+K Primary+S` | 打开键盘快捷键 |
| `Primary+B` | 显示/隐藏主侧栏 |
| `Primary+J` | 显示/隐藏底部面板 |
| `Primary+Shift+M` | 打开问题面板 |
| ``Ctrl+` `` / ``Ctrl+Shift+` `` | 切换/新建终端 |
| `Primary+Shift+F` / `Primary+Shift+H` | 文件中查找 / 替换 |
| `Primary+\` | 向右拆分编辑器 |
| `Primary+1` / `Primary+2` | 聚焦第一/第二编辑器组 |
| `F2` | 重命名符号 |
| `F12` / `Alt+F12` | 转到 / 速览定义 |
| `Primary+F12` | 转到实现 |
| `Shift+F12` | 转到引用 |
| `F8` / `Shift+F8` | 下一个/上一个问题 |
| `Primary+.` | 快速修复 |
| `Primary+Shift+Space` | 参数提示 |
| `Primary+K Primary+I` | 显示悬停 |
| `Shift+Alt+F` | 格式化文档 |
| `Primary+Shift+B` | 运行生成任务 |
| `F5` / `F6` / `Shift+F5` / `Primary+Shift+F5` | 启动-继续 / 暂停 / 停止 / 重启调试 |
| `F10` / `F11` / `Shift+F11` | 单步跳过 / 单步进入 / 单步跳出 |

## 仓库结构

```text
├── assets/                         # 应用图标与品牌图像
├── src/
│   ├── AwA.Code.Core/              # 无 UI 依赖的领域服务与契约
│   │   ├── Commands/               # 命令、菜单、上下文键、键位平台
│   │   ├── Configuration/          # JSONC 架构、分层设置、信任存储
│   │   ├── Debug/                  # DAP 客户端、会话、launch 脚手架
│   │   ├── Editing/                # UTF-16 坐标与工作区编辑事务
│   │   ├── Extensions/             # VSIX、Open VSX、生命周期与兼容逻辑
│   │   ├── Foundation/             # 作用域、生命周期、诊断、内存、最近工作区
│   │   ├── Git/                    # Git 领域服务与 porcelain 解析器
│   │   ├── LanguageServices/       # LSP 配置、生命周期、诊断
│   │   ├── Languages/              # 语言注册表与本地补全
│   │   ├── Layout/                 # 嵌套编辑器布局树与尺寸求解器
│   │   ├── Recovery/               # 布局与热退出草稿持久化
│   │   ├── Search/                 # 工作区搜索/替换引擎
│   │   ├── Snippets/               # VS Code 片段目录与展开
│   │   ├── Tasks/                  # VS Code 任务模型、图规划、运行器
│   │   └── Terminal/               # PTY/pipe 终端会话
│   ├── AwA.Code.Desktop/           # AwAUI 应用、工作台、视图与壳层集成
│   └── AwA.Code.ExtensionHost/     # 锁定版 Code OSS 宿主构建器与 TypeScript RPC 桥
├── tests/AwA.Code.Tests/           # xUnit 领域与挂载工作台测试
├── AwA.Code.slnx                   # .NET 解决方案
└── design/                         # 可选本地证据/原型；被 git 忽略
```

`AwA.Code.Core` 有意不依赖 AwAUI。`AwA.Code.Desktop` 负责组合平台适配、视图、命令与功能生命周期。`AwA.Code.ExtensionHost` 不是 .NET 工程，而是 Node/TypeScript 构建工具和运行时桥。

## 安全模型说明

- Workspace Trust 与扩展信任是两个独立决定，也使用独立存储。
- 安装 VSIX 不等于激活。第三方代码执行前必须经过哈希/路径绑定的显式信任。
- 任务、调试、语言服务器与扩展属于进程执行面，会按 Workspace Trust 与用户层策略进行门禁或校验。终端同样是显式进程执行面，并按平台使用 PTY 或 pipe 行为。
- Open VSX 下载有大小边界；注册表提供校验元数据时，SHA-256 不匹配会在安装前中止。
- 诊断日志应清理路径，避免记录文档正文或秘密输入值。

## 贡献

目前还没有独立贡献指南。提交修改前请：

1. 保持 `Core` 不依赖 AwAUI/Desktop。
2. 工作台动作应通过稳定命令 ID 与显式生命周期路由，不要复制临时 UI 事件路径。
3. 在分屏、异步回调、扩展编辑与保存冲突中保持文档/版本语义。
4. 视情况同时补充纯领域测试与挂载工作台 xUnit 测试。
5. 运行 `dotnet build AwA.Code.slnx` 与 `dotnet test AwA.Code.slnx`。
6. 不要超出固定、可复现的 VSIX/版本/API/测试矩阵宣称扩展兼容性。

## 许可证

仓库根目录尚未添加许可证文件。扩展宿主构建器会为其构建的上游宿主产物复制 MIT Code OSS 许可证与第三方声明，但这并不等同于为 AwA.Code 自身源码指定许可证。
