# 界面语言与第三方本地化

**状态：已支持内置双语、VSIX 本地化，以及社区工作台语言包的本地和 Open VSX 商店安装。** 英文模式回归覆盖命令面板、设置、资源管理器、编辑器右键菜单、Testing、About/Update、运行和调试、源代码管理、搜索、扩展视图、辅助侧栏与状态栏。平台/控件原生文案以及用户或扩展自行提供的名称仍按其来源显示。这里的「界面语言」不等于文件的 `languageId`、区域格式、输入法、终端语言或 LSP/DAP 的输出语言。


在管理菜单、用户设置或命令面板运行「配置显示语言 / Configure Display Language」可选择英语、简体中文或跟随系统。选择后在下一次完整启动生效，不自动关闭窗口。也可运行 `awacode --locale en`、`awacode --locale zh-CN` 或 `awacode --locale auto` 临时覆盖本次启动。

## 原始缺口与后续改造入口

| 原始缺口 | 改造入口 |
| --- | --- |
| 工作台中英文直接写在组件和命令注册里，标签、提示、空状态等没有统一消息目录。已有双语 README 不代表产品界面已本地化。 | 先迁移 [Workbench.Layout.cs](../src/AwA.Code.Desktop/Workbench.Layout.cs)、[Commands.cs](../src/AwA.Code.Desktop/Commands.cs) 和 [Workbench.Configuration.cs](../src/AwA.Code.Desktop/Workbench.Configuration.cs)。 |
| [Program.cs](../src/AwA.Code.Desktop/Program.cs) 已能在建窗前读启动参数和 profile；工作区配置则在工作台生命周期内解析。 | 在启动阶段解析一次 UI locale，向应用作用域注入不可变快照。新窗口、工作区切换和宿主重启复用它，不自行探测。 |
| [VSIX 检查器](../src/AwA.Code.Core/Extensions/VsixPackageInspector.cs) 读取并校验 `package.json`；安装状态保存了清单，桥又单独读取原始清单。 | 为已验证的清单增加本地化展示投影；桌面端与扩展端使用同一份有效文案，不改变存储中的身份和权限。 |
| [扩展桥](../src/AwA.Code.ExtensionHost/bridge.ts) 写死 `appLanguage: 'en'`，`$fetchBuiltInBundleUri` 返回空，也未实现 `$fetchBundleContents`。 | 按锁定版 Code OSS 契约传递有效 locale，补齐第三方 `vscode.l10n` 读包路径，不重写 `vscode` API。 |

## 系统检测、回退与切换

**优先级：本次启动的 `--locale` → 启动 profile 的 `<profile>/locale.json` → 系统界面语言优先列表 → `en`。** 文件只存用户选择，如 `{"locale":"auto"}` 或 `{"locale":"zh-CN"}`；缺失或损坏时按 `auto` 启动，损坏时记录诊断，不把探测结果写回。`--locale=auto` 可临时忽略保存的选项；命令行格式无效时报用法错误，有效但未安装的语言按下面规则回退。工作区设置、`[languageId]` 块、远端和扩展都不能改写这项选择。一个进程内所有窗口使用同一界面语言；会话期间不因系统语言、工作区或配置文件变化而重建 UI。

1. **获取系统偏好。** macOS 使用 Foundation 的有序首选语言，验证打包后的 `.app` 能识别每应用语言，并让 [发布脚本](../scripts/package-release.mjs) 声明内置支持的 locale。Windows 优先读用户 MUI 首选语言（`GetUserPreferredUILanguages`），不拿区域数字格式当显示语言。Linux 按 POSIX 消息 locale 优先级 `LC_ALL` → `LC_MESSAGES` → `LANG` 确认基础值，非 `C`/`POSIX` 模式下优先尝试 `LANGUAGE` 中的有序项；处理下划线、编码后缀和已知脚本修饰。平台查询不可用时才用 `CultureInfo.CurrentUICulture` 兜底。启动时获取，不读工作区内容、地理位置或网络，也不启动 shell 探测。
2. **匹配支持的语言。** 规范化 BCP 47 标识（比较忽略大小写）。对每个偏好按精确 → 同脚本的父级或明确别名 → 不冲突的通用语言匹配，再试下一个偏好。内置 `en` 和 `zh-CN`；`zh-Hans`、`zh-SG` 和无脚本、无地区的 `zh` 可匹配 `zh-CN`；`zh-Hant`、`zh-TW`、`zh-HK`、`zh-MO` 不回退到简体。只有已安装、已启用且兼容的语言包参与匹配，未安装不联网下载。显式语言不可用时仍尝试其兼容父级；都不可用则回 `en`，保留原选择且不改走系统列表。这里的「回退」发生在语言选择；选定后单条消息缺失才逐条回到兼容父级语言的文案、再到内置 `en`。
3. **管理入口。** 设置、管理菜单和命令面板共用 `workbench.action.configureLocale`，选项用语言自称（例如 `English`、`简体中文`），同时显示「跟随系统」、当前实际语言、待生效语言和不可用原因。保存用临时文件原子替换；失败不报告已生效。首版提示下次完整启动生效，不自动关闭窗口。以后若增加「重启并应用」，走普通关闭/恢复流程：尊重未保存文档、终端/调试会话和关闭取消，不复用更新器的强制关闭，也不携带会覆盖新选择的旧 `--locale` 参数。

| 输入示例 | 启动结果（仅有内置语言） |
| --- | --- |
| 首次启动，系统 `zh-Hans-SG` | `zh-CN` |
| 系统 `[zh-Hant-TW, zh-Hans-CN, en-US]` | `zh-CN`，匹配第二项，不是把繁体转作简体。 |
| 系统 `[zh-Hant-TW, en-US]` | `en` |
| 保存 `en`，系统 `zh-CN`；本次使用 `--locale=auto` | 本次 `zh-CN`，下次无参数仍为 `en`。 |
| 保存 `ja` 后卸载日语包，系统 `zh-CN` | `en`，保留 `ja`，安装并启用相应包后恢复。 |

## 工作台消息目录

- 在 Core 放 locale 解析、profile 存取和目录校验；Desktop 负责实际消息目录、选择器和渲染；Extension Host 消费同一个启动快照的有效 locale。快照至少区分请求语言、实际语言、选择来源与回退原因。区域格式继续使用用户的区域文化，不修改进程级 `CurrentUICulture`；协议、设置文件、时间戳、命令和 ID 比较继续用不变规则；不为界面切换而改全局 `CurrentCulture`、`LANG` 或用户终端环境。
- 以英文为完整源目录，简中为首个内置译本。消息用稳定语义 ID（如 `workbench.explorer.openFolder`），构建期校验并生成强类型键和格式化入口；译文使用可重排的命名参数，不拼接半句。数量文案按消息所属译本的复数规则选择，不用 UI 的区域数字格式来选单复数；发布语言包协议前定义复数变体及 `other` 回退。开发和 CI 检查缺键、重复键、未经定义的占位符和必需变体；运行时坏条目逐条回退，不让启动失败。
- 目录随应用发布，英文回退始终可用。按作用域共享只读索引，只加载有效语言链、英文回退及必要的扩展缓存，不在渲染循环读盘。Core 可向 UI 交付错误码和参数以便格式化；外部工具的原始输出、扩展发来的已渲染文案、文件名、用户输入不做二次翻译。
- 只换展示层，包括标题、菜单、设置说明、通知、工具提示、无障碍名称和空状态；不能把译文作 UI `Key`、命令/设置/视图 ID、`when` 条件、快捷键配置或持久化键。命令选择器搜索已译标题、英文原标题和命令 ID。自有文案先迁移；AwAUI/Arc 控件内部文案需走公开接口或上游支持，系统原生对话框由 OS 决定，不改 Arc 的 NuGet 依赖来绕过。RTL 需要单独验收布局和输入，未通过前不开放为 UI 语言。
- JSON 热路径使用 `JsonDocument` 或源生成 `JsonTypeInfo`；协议用 `Utf8JsonWriter`。目录或资源通过静态注册加载，不做程序集成员发现、反射序列化或运行时代码生成。

## 第三方：扩展本地化和应用语言包是两条独立路径

### A. 现有 VSIX 翻译自己的功能

| 扩展作者提供什么 | AwA.Code 做什么 |
| --- | --- |
| `package.json` 展示字段中的 `%command.hello%` + `package.nls.json` + `package.nls.zh-cn.json` 等。 | 只对支持的展示字段投影：扩展名称/简介、命令标题/类别、菜单/视图标签、设置说明等。匹配有效语言，允许兼容父级；缺键、空译文或坏文件回退到可用父级、默认包，再保留原始 `%key%`。语言不会改写命令 ID、入口路径、配置默认值、可执行参数、权限或档案中的扩展身份。只声明贡献的扩展不必启动 Node。 |
| `package.json` 声明 `"l10n": "./l10n"`，提供 `l10n/bundle.l10n.zh-cn.json`，代码调用 `vscode.l10n.t(...)`。 | 桌面在 `initialize` 传 `uiLocale`，桥将其规范化成 Code OSS 的小写 `environment.appLanguage`（因此 `vscode.env.language` 为 `zh-cn`）。补齐 `MainThreadLocalization.$fetchBundleContents`，只读取当前宿主已启用扩展预先登记、校验过的语言文件 URI，不做通用文件读接口。保持锁定版 Code OSS 的精确 bundle 文件名行为：找不到该文件、损坏或缺键时用 `l10n.t` 的源文案；不为父级回退伪造 `vscode.l10n.uri`。旧桥不识别新增字段时能按 `en` 启动，但不计为本地化兼容。 |
| Webview 自带语言目录。 | 扩展通过 `vscode.env.language` 选择自己的资源，或把它发给 Webview 并设置 `lang`；宿主不注入译文、不改写第三方 HTML 或 CSP。 |

Core 的 [ExtensionManifestLocalization](../src/AwA.Code.Core/Extensions/ExtensionManifestLocalization.cs) 从包内文件生成展示投影。Desktop 按已验证的安装描述符缓存译文；桥只应用同一批精确路径补丁，且原始 `%key%` 必须吻合。工作台、设置描述和 `extension.packageJSON` 不会各自选择不同的语言。安装清单和 profile 的原始状态不会被翻译覆盖。桥的 `extensionLocalization` 能力是可选的；旧桥仍可启动，但不具备这项兼容。`vscode-nls` 旧版运行时和 Code OSS 内置扩展语言包不在本阶段。

#### 未修改 VSIX 验证

| Open VSX 原包 | SHA-256 | 验证内容 |
| --- | --- | --- |
| [Material Icon Theme 5.41.0](https://open-vsx.org/api/PKief/material-icon-theme/5.41.0/file/PKief.material-icon-theme-5.41.0.vsix) | `80dde1f393b9be78f372eab9056ade2333c675dee3f48d43d1dbd081236a97d2` | 实际安装原包。禁止启动 Node 时，命令 `material-icon-theme.toggleIconPacks` 仍显示「Material Icons: 选择一个图标包」，设置说明显示「选择一个图标包。」，默认值仍为 `angular`；原始安装清单仍存 `%key%`。原包没有为 `changeRootFolderColor` 提供简中译文，实机扩展详情显示回退英文「Material Icons: Change Root Folder Color」。覆盖发布包使用的 `package.nls.zh-CN.json` 大小写。 |
| [YAML by Red Hat 1.20.0](https://open-vsx.org/api/redhat/vscode-yaml/1.20.0/file/redhat.vscode-yaml-1.20.0.vsix) | `2444cd02a7a401eb1528790e6073152d3cc3da5c7c4ddd08140a034d21168a08` | 通过公开 `extensions.getExtension(...).activate()` 激活未修改原包，锁定的 Code OSS 宿主实际读取包内 `dist/l10n/bundle.l10n.zh-cn.json` 并正常退出。这项验证不宣称 YAML 语言服务器的诊断已被翻译，也不覆盖该扩展的所有功能。 |

自有探针另外验证 `vscode.env.language`、`vscode.l10n.t` 的位置参数和命名参数、通知实际译文，以及缺键、空/非字符串译文、缺文件、坏 JSON、越界路径和符号链接时的原文回退。

复跑时把两份原包保存到本地路径并设置 `AWACODE_MATERIAL_ICON_LOCALIZATION_VSIX` 和 `AWACODE_YAML_LOCALIZATION_VSIX`。测试会校验上述哈希，不下载或修改原包：

```sh
export AWACODE_EXTHOST_DIR="$PWD/src/AwA.Code.ExtensionHost/obj/dist"
node src/AwA.Code.ExtensionHost/build.mjs --out "$AWACODE_EXTHOST_DIR" --standalone
dotnet test tests/AwA.Code.Tests/AwA.Code.Tests.csproj -c Release --filter \
  'FullyQualifiedName~ExtensionLocalizationTests|FullyQualifiedName~WorkbenchProjectsExtensionPresentation|FullyQualifiedName~WorkbenchPropagatesDisplayLanguage|FullyQualifiedName~UnmodifiedMaterialIconTheme'
```

### B. 社区发布 AwA.Code 工作台语言包

第三阶段已支持本地安装社区 VSIX，使用 **AwA.Code 专用**的声明式 `contributes["awacode.languagePacks"]`。发行者可独立分发 VSIX，或发布到 Open VSX 并加入社区语言包筛选；社区包不跨扩展替别人的扩展提供翻译。每个包声明一个语言和一个目录：

```json
{
  "contributes": {
    "awacode.languagePacks": [
      {
        "locale": "ja",
        "languageName": "Japanese",
        "localizedLanguageName": "日本語",
        "catalogApiVersion": 1,
        "path": "./translations/ja.json"
      }
    ]
  }
}
```

- **安装与启用。** 在扩展面板的「…」菜单选择安装本地 VSIX，然后在「已安装」中点「启用语言包」。安装默认禁用；启用不授予扩展或工作区信任，不启动 Node。每个 locale 同时只能启用一个发行者；更新到新摘要需要重新启用，不会自动切换发行者。启用后可在「配置显示语言」里选择语言，或继续「跟随系统」。应用完整重启后生效，新窗口与当前进程共用启动时快照。禁用或卸载后，下次启动自动重新匹配；原先手动选中的语言若不可用则回退英文，但保留偏好。
- **纯数据边界。** VSIX 只可包含 `extension/package.json`、`extension/translations/<name>.json`、标准 VSIX 元数据，以及可选的 README、CHANGELOG、LICENSE。没有 `main`、`browser`、激活事件、运行依赖、脚本或其他贡献。包须为通用平台，且 `engines.vscode` 匹配宿主。仅支持从左到右书写的新增语言；内置 `en`、`zh-CN` 及其匹配别名不可覆盖。启动只读取 profile 中与启用状态原子保存的索引，校验目录文件摘要，不恢复档案或遍历已装扩展。
- **目录 API v1。** [JSON schema](../samples/language-packs/catalog-v1.schema.json) 描述文件结构；CLI 导出的英文源目录是允许翻译的消息 ID 清单。每个值是纯文本，保留英文原有编号占位符的个数与编号，可以重排，不支持 HTML、控制字符、格式控制字符、自定义格式串或外部资源。最大 256 KiB、2,048 条，每条最多 4,096 个 UTF-16 代码单元；未知、安全敏感或占位符不匹配的键忽略，缺词尝试兼容父目录，再用内置英文。信任、权限、安装及语言管理提示、危险操作确认不会读取社区文案。若没有任何可用译文，语言包不参与匹配。
- **VS Code 的语言包不是替代品。** `contributes.localizations` 的消息 ID 面向 Code OSS，不会用于 AwA.Code 工作台。扩展自身译文仍按第二阶段的 `package.nls` / `vscode.l10n.t` 路径读取。

#### 在商店发现、查看和安装

- 在扩展商店的筛选菜单选择「社区语言包」，或输入 `@languagepacks`。可在后面加关键词，例如 `@languagepacks Japanese` 或 `@languagepacks 日本語`。列表和详情都能发起下载；安装完成后再点击「启用语言包」，并在显示语言里选它或跟随系统，完整重启后生效。
- 发行者在 `package.json` 设置 `"categories": ["Language Packs"]`，并在 `keywords` 中加入 **`awacodelanguagepack`**（一个完整的关键字，不加空格或连字符）。推荐同时加入语言标签、原文语言名和英文语言名。使用自己的 Open VSX 发布命名空间，按 Open VSX 的正常发布流程上传 VSIX。筛选使用当前配置的 Open VSX 服务，核对候选版本的分类和标签，普通 VS Code 语言包不会混入。镜像需提供 Open VSX 搜索和版本详情 API。
- 商店分类和标签只是发行者提供的发现信息。实际安装时沿用本地纯数据校验，并对同一份隔离归档核对扩展 ID、版本和下载摘要（服务提供 SHA-256 文件时也核对该文件）。如果商店条目指向普通扩展、混合包或保留语言，安装失败，不会改走普通扩展安装或授予执行信任。已有语言包的更新仍沿用新摘要重新启用的规则。

#### 打包和本地验证

复制 [日语样例](../samples/language-packs/ja)，换成自己的 `publisher`、`name`、语言标识和目录文件。运行 `AwA.Code --export-language-pack-source`（开发环境用下面的 `dotnet run`）获取当前版本允许翻译的键。请保留键并翻译值，未译条目直接省略。键所在的命名域表示文案位置，例如 `palette` 是命令面板、`explorer` 是资源管理器，`command.*` 是命令标题而不是命令 ID 的译文。无需安装 npm 依赖即可生成并独立发布 VSIX：

```bash
dotnet build src/AwA.Code.Desktop -c Release
dotnet run --no-build --project src/AwA.Code.Desktop -c Release -- --export-language-pack-source > /tmp/awacode-en.json
python3 scripts/package-language-pack.py samples/language-packs/ja /tmp/awacode-en.json /tmp/awacode-ja.vsix
```

脚本校验公开键和模板变量，只打包数据；安装时应用仍独立校验 VSIX、语言和兼容范围。样例故意没有提供 `timeline.title`，自动匹配 `ja-JP` 时 Explorer 和 Settings 为日语，Timeline 保留英文。可用 `--locale en` 或 `--locale zh-CN` 临时切回内置语言，无需先卸载包。

## 实施顺序与验收

第一阶段使用静态 C# 目录、稳定消息键和可重排的编号占位符；命令继续用原 ID 注册，设置继续用原 key 读写。`UiLocaleSnapshot` 同时驱动工作台译文和 VSIX 宿主的 `uiLocale`，`IUiLanguageCatalog` 读取内置目录和通过验证的 profile 目录。目录 API v1 使用编号参数，命名参数与复数变体不在本阶段。

| 阶段 | 交付 | 验收 |
| --- | --- | --- |
| 1. 内置双语和自动选择 | `Core/Localization` + 启动 profile 存储 + `--locale` + 启动快照 + 语言选择器；首批贯通管理菜单、命令面板、设置、资源管理器、常见通知及无障碍文案，再迁移其余工作台。 | 注入假系统提供者测试优先级、脚本、无效 locale、坏文件、显式选择保留和每条消息回退；macOS/Windows/Linux 真实桌面冷启动验收。多个窗口同语，不改变文档、快捷键、区域格式或终端环境；伪本地化和长文案检查截断及焦点。未迁移区域列明，不宣称全界面双语。 |
| 2. 扩展本地化 | 同一 locale 传到宿主，支持 `%key%` 和 `vscode.l10n.t` 两条数据路径。 | 对照锁定版 Code OSS；自有探针覆盖原文/译文/损坏包/路径拒绝，再用至少一个未修改 VSIX 验证。用同一 locale 核对命令注册、配置说明、`extension.packageJSON`、`vscode.env.language` 与实际通知。禁用 Node 仍能看到声明式译文。 |
| 3. 社区包 | 公开 schema、打包工具、日语样例及 Open VSX 筛选、详情和安装。 | 本地或从商店安装后默认禁用；验证错标包拒绝、显式启用、自动匹配和缺词回退。无网络、无 Node、未信任工作区时仍可使用已启用的包。 |

实现后使用 `awaui-debug` 实看中英文及长文案，对应 [CI](../.github/workflows/ci.yml) 补跨平台用例；按仓库要求跑 Desktop Release 的 Native AOT/Trim 分析（零告警、零错误）和宿主退出测试（无遗留子进程）。LSP/DAP 的可选 `locale` 传播另做协议与适配器检查，不随首版界面语言改动。

## 首次启动引导

全新档案首次启动时，工作台在应用窗口内显示三步引导：**显示语言 → 导入配置（可跳过） → 进入工作台**。引导里切换语言会立即预览中英文，但工作台仍使用启动时的语言快照；完成引导会保存选择，下次正常启动时生效。没有检测到其他编辑器也可以手动选目录，或直接跳过导入。显式打开某个文件时不会用引导打断编辑，完成过引导的档案也不会重复进入。

引导不会授予工作区信任。完成以后，如果当前文件夹需要确认，才显示独立的工作区信任提示；提示从内置目录读取，不使用社区译文。可使用 `--no-first-run` 跳过引导，旧的 `--no-first-run-import` 开关继续兼容。

#3 的 Windows 安装包验收：在显示语言为英文的 Windows 上安装新版，用全新档案启动（不加 `--locale`），确认引导自动显示英文；跳过导入，进入工作台时仅在需要时显示英文的工作区信任提示。选择保持受限模式后，确认欢迎页和 **Help → Configure Display Language** 为英文，可保存另一种语言并在下次启动时生效；原档案完成后不重复显示引导。这里的全屏指占据应用窗口，不会切换系统全屏模式。
