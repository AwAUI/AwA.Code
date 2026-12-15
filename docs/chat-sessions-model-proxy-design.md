# 15 · 扩展聊天会话与语言模型代理

状态：生产能力尚未实现。[阶段 A](../scripts/chat-compat/README.md) 已锁定原版 VSIX 并验证第三方代理的本地 fixture 链路；真实 Responses 后端仍待验证。协议基线：Code OSS **1.150.0**，锁定提交 `c1c08d4bc39acf595a956a93846b9cd257d466af`。首个未修改 VSIX 对照目标：`openai.chatgpt@26.51212.32238`（macOS arm64）；最终以归档的原包哈希和双端报告为准。

## 目标与边界

完整支持该基线的 `chatSessionsProvider` 和 `languageModelProxy`：从声明、授权、激活，到真实会话及模型请求、UI、取消与销毁。须分别覆盖列表型会话（例如 Codex 自己绘制对话）和通过内容提供方接入的原生 Chat 会话。不是去掉安装拦截、塞空实现，或用 Webview 代替全部原生能力。

为了履行两个提案，范围包含 `ChatParticipant` / `LanguageModelChat` 的实际依赖路径、原版 Codex 所需的只读自定义编辑器，以及一个可接通真实服务的代理提供方。不等于兼容所有 Chat / LM 私有提案、可编辑 Custom Editor、Notebook 执行器、远程宿主或复刻 Copilot 商业服务。提案可表达的 Notebook 编辑等内容仍必须正确解码和展示；未实现的编辑执行应给出明确诊断，不可报告已应用。若某条提案行为受宿主能力所限，兼容矩阵须列为差异，不能无条件宣称完全等价。

## 上游事实和对照样本

| 事实 | 锁定源码 |
| --- | --- |
| `chatSessionsProvider` 包含已弃用的 list provider、controller、内容 provider、会话项和输入状态；`chatSessions` 清单注册产生 `onChatSession:<type>`。 | [提案声明][session-dts]、[贡献点与服务][session-workbench] |
| 真实 ExtHost 处理 JS 对象、事件、旧 provider 到 controller 的适配、类型转换、取消令牌。工作台处理注册、会话加载、进度归并、选项和 UI。 | [API gate][api]、[协议][protocol]、[ExtHostChatSessions][ext-sessions]、[MainThreadChatSessions][main-sessions] |
| `languageModelProxy` 是消费端：`isModelProxyAvailable`、`onDidChangeModelProxyAvailability`、`getModelProxy()`，返回带 `uri`、`key`、`dispose()` 的对象。锁定版实现的可用性实际取决于**当前 ExtHost 中有无注册 provider**。未注册会拒绝获取；已注册也可能获取失败。 | [消费端提案][proxy-dts]、[ExtHostLanguageModels][ext-lm] |
| 注册端 `lm.registerLanguageModelProxyProvider` 属于另一个提案 `chatParticipantPrivate`，不是 `languageModelProxy` 给出的权限。上游 Copilot 贡献根据 token/配置注册或注销，provider 为消费者启动带 nonce 的 loopback Responses 服务。 | [注册端提案][private-dts]、[注册条件][proxy-contrib]、[provider][proxy-provider]、[HTTP 实现][proxy-server] |
| 上游按扩展分配提案；`enabledApiProposals` 是声明，并非授权。 | [ExtensionsProposedApi][proposals] |

本机包的静态审计（没有运行扩展）：声明 `openai-codex` 会话类型、`chatSessions/newSession` 下的 `chatgpt.newCodexPanel`、`chatgpt.conversationEditor` 只读自定义编辑器（`openai-codex:/**/*`）和两个侧栏容器入口。JS 使用 `registerChatSessionItemProvider`、`vscode.openWith`、`TabInputCustom`，并在选择相应推理模式时把代理的 URI/key 交给 Codex 后端，`wire_api` 为 `responses`。因此**双端验收必须实际点击原生会话列表中的 Codex 条目，打开/复用自定义编辑器**。不能用“侧栏能打开”代替；也不能用 Codex 的列表型 provider 代替原生内容 provider 的验收。

## 1. 一处策略，三层核验

1. Core 提取 `ProposedApiPolicy`，替代 `VsixHostEnvironment.AllowProposedApis` 的全量布尔判断。许可条件是 **已实现并已启用的版本化能力 × 规范化扩展 ID 的许可 × 包声明**。VSIX 安装、重载/升级和激活用同一政策。保留 `ProposedApiUnsupported` 失败分类，细分未知、尚未实现、未授权、宿主桥缺失/不匹配。运行时缺少配置好的模型 provider **不**等于 API 未实现，不应拒装。
2. 默认产品清单只授予验证过的扩展所需提案（首个 `openai.chatgpt` 的两项）；开发/测试可为指定扩展显式配置已实现的提案，不能用通配；未知提案始终拒绝。首方代理提供方单独授权；如果仅实现注册方法，不得因此将 `chatParticipantPrivate` 整项标为通用兼容。升级后超出许可的声明必须重新审批或继续禁用。
3. 启动描述绑定已核验的包及入口、许可提案和 host generation。`loadExtensionDescription` 以该快照写入**有效** `IExtensionDescription.enabledApiProposals`，不透传清单权限。逐项握手（如 `chatSessions/1`、`languageModelProxy/1`、`readonlyCustomEditors/1`），老桥仍可运行原有扩展，不激活依赖它没有通告的能力。阶段性实现可在探针配置下启用，正式包仅在整项验收后开放。
4. 保留现有安装确认、包完整性、工作区信任检查。设置中的模型接入许可独立于扩展许可和工作区信任。禁用、卸载、撤销信任、窗口关闭或宿主退出都撤销动态能力。以上不是 Node 沙箱，不保证隔离已在同一个可信宿主进程内运行的第三方代码。

## 2. 会话跨进程协议与所有权

沿用 Code OSS `PersistentProtocol` / `RPCProtocol`，不重写 `vscode.chat`。`bridge.ts` 为 `MainContext.MainThreadChatSessions` 接入实际 actor，反向调用 `ExtHostContext.ExtHostChatSessions`；`MainThreadChatAgents2` 仅先实现会话所需的参与者注册、元数据与请求/进度路径。桥和 .NET 继续使用双向 NDJSON v2；必要的二进制和 URI 显式编码，不把 JS 回调对象或密钥放上总线。`baseline.json` 在实施时增加两份提案及关键 actor / converter 文件的哈希。

| 方向 | 覆盖行为 |
| --- | --- |
| ExtHost → 工作台 | controller 注册/能力更新/注销、item delta 和单项更新、untitled commit；内容 provider 注册/注销，旧版 options 和新版 input-state 更新；progress chunk、anchor resolve、complete。对应 `MainThreadChatSessionsShape` 全部方法。 |
| 工作台 → ExtHost | refresh、可见项 resolve、归档状态回传、新建；提供/释放内容、继续 prompt（附历史、模型、选项、参与者、附件）、中断进行中响应、fork；读取/回写旧版 options 和读取新版 input state。对应 `ExtHostChatSessionsShape` 全部方法。 |

- Core 登记 `contributes.chatSessions`，复用 VSIX 清单经校验的贡献快照（包括别名、`when`、菜单、picker/附件及能力标志）；按类型惰性激活。`alternativeIds` 解析到主类型；冲突时诊断并拒绝第二个所有者，不按安装顺序抢占。列表 provider 与内容 provider 可各自存在。菜单按当前选择的 `chatSessionType` 计算，命令进入已有命令路由并保持原上下文。
- **注册 RPC 没带扩展 ID**。不能从 session type 或最后激活过的扩展反推身份。对锁定的 ExtHost 注册路径添加小范围构建适配：在掌握实际 `IExtensionDescription` 的调用点，向配对桥传送扩展所有者与注册信息，见 [ExtHost 实现][ext-sessions]；使用版本化记录与注册一起处理并先复核授权、声明、类型和重复注册。验证旧 provider 适配经过同一道校验。继续由真正的 ExtHost 实施 API gate，不写入原包或伪造其标识。
- 传输键：`(generation, owner, registrationKind, handle)`，请求再加 URI、操作序号及 `requestId`。controller/content 的 handle 独立编号。会话资源用 VS Code URI components（保留 scheme、authority、path、query、fragment，并按上游 URI 规则比较），不是文件路径。`legacyResource` 只在同 scheme、同所有者与作用域内透明迁移归档/固定/已读；untitled→正式 URI 只提交一次，同时改写标签、选择、活动进度的路由，保留短暂的同代次别名处理在途消息。
- 会话状态：`Loading → Ready → Streaming → Ready/Failed`，以及独立 `Disposed` 终态；取消/用户不确认中断和后端失败区分。注册和活动请求先建立，再发内容/请求调用：上游 `activeResponseCallback` 可能在内容 RPC 返回前发送 `ongoing` 进度；挂起期间有界缓冲，历史就绪后合并一次。普通请求与 `ongoing` 分开关联；后者不能用 handler 的返回冒充结束。每个流有序批处理、流量上限和唯一终止；超限取消并报错，不裁掉结构化事件。超时、取消或断连后丢弃迟到结果；禁用/撤信时绕过普通关闭的用户确认，直接撤销能力。
- Core 持有列表/输入/会话状态快照、流 reducer 和取消作用域。Desktop 只消费快照和派发意图，UI 更新批处理；不能从 RPC 读循环内等待用户操作。用现有 `Utf8JsonWriter` / `JsonDocument` 和 source-gen JSON DTO；进度按 `kind` 显式解码和版本化，覆盖锁定基线**由该提案的流能产生**的 markdown、引用、任务、附件、工具进度、确认、编辑和用量等；未知变体静态诊断且不执行。Markdown/引用走可信渲染与打开策略，修改走已有工作区编辑和审阅入口；流内容不能自行执行命令或绕过信任。

## 3. 工作台：原生会话和扩展自绘并存

- 在现有 Workbench / Arc 布局中增加 Sessions 列表与原生 Chat 编辑器入口。支持刷新、类型切换、可视区懒解析、状态和时间展示、归档/固定/已读、文件改动与 diff、恢复/新建/续聊/fork、停止和可访问的流式反馈。选项区按 provider 的 groups、可选值、锁定规则和默认值展示，处理双向变更，过时响应不得覆盖新选择；历史与活动流分别呈现。未提供某项 capability 时 UI 不展示假按钮。
- 打开 session URI 时按上游编辑器解析规则路由：如果该 URI 匹配 owner 的自定义编辑器，由现有 Webview 基础设施承载；否则如有原生内容 provider 则打开原生 Chat。无匹配时报告无法打开，不把文本编辑器当后备，不主动给列表型 provider 构造聊天模型。会话新建优先遵循 `chatSessions/newSession` 命令或已注册 handler 的原版行为。
- 补齐 Codex 依赖的只读 Custom Editor 子集：`customEditors`/selector/priority、`onCustomEditor:<viewType>`、`vscode.openWith`、`MainThreadCustomEditors` 注册、`ExtHostCustomEditors` 的 document/editor resolve 和最后一个租约销毁；复用 `Workbench.Webviews` 的安全策略、消息和 panel state；把准确的 `TabInputCustom`、URI、viewType 和 tab 变更送回宿主。区分文档模型、tab 和可回收的 Webview 挂载；切组/回收不应重建文档或误销毁其他视图。双端检查 Codex 两个侧栏贡献和 `when` 条件，不能硬编码品牌或对其伪报 VS Code 版本。参考 [上游 ExtHostCustomEditors][custom-editors] 与 [编辑器解析][custom-editor-resolver]。
- 扩展是会话历史的事实来源。工作台仅持久化按 profile、workspace、owner 和 resource 隔离的非敏感 UI 状态（选中项、布局及必要的恢复键、归档/已读/固定），原子写入且有上限；恢复时重新激活并取历史，不把提示词、响应、代理地址和 key 写入宿主日志、布局文件或诊断。多窗口各自持有运行时会话，不共享进程内句柄。

## 4. 语言模型：代理与请求模型分别落地

**代理（`vscode.lm`）**：复用锁定版 `ExtHostLanguageModels` 的 getter、event、`getModelProxy()` 和 provider 注册；没有 provider 时 `false`、获取明确失败，有 provider 尚未启动/返回空时保留“已注册但获取失败”的区别。真实提供路径必须在同一个 ExtHost 注册；不能把 availability 硬编码为 true、返回假 URI，或自动授予外部扩展 provider 权限。

首个出货路径建议采用 **AwA.Code 受信任的内置 provider + 用户显式配置的 Responses 后端**。内置 provider 通过锁定注册路径公开一个租约；凭据由 profile 的安全凭据设施（没有则先补齐，或由测试/启动环境注入）管理，不读取 VS Code/Copilot 的登录数据，不冒充 Copilot 授权，不把本机代理 key 当成上游凭据。配置与凭据就绪时注册，清除、失效或撤权时注销并撤销所有在途租约。上游 Copilot provider 接入可做单独兼容项，涉及其实际可用性、认证和私有 API，不作为默认依赖。

- 内置 provider 通过私有、版本化的控制通道向受监管的代理服务申请租约，实际 HTTP 数据面不走 NDJSON。每次获取生成独立、短期、可撤销的访问 key，绑定消费者、窗口代次和模型策略；返回 loopback URI、key 和幂等释放函数。所有者是 broker/supervisor，不依赖消费者正确调用 `dispose()`；宿主退出、授权撤销和窗口关闭也取消未完成请求并关监听器。实际扩展 provider 的生命周期仍遵守其实现；内置 provider 额外保证失效回收。
- 锁定上游用 `POST /v1/responses`、`/responses`、`//responses` 和 bearer nonce；先实现该数据面、SSE 事件序列、错误与中止语义，并以同包行为校验；不假设需要 `/chat/completions`。只绑定 loopback 和随机端口，校验 Host / bearer、拒绝跨来源浏览器调用，不接受请求指定上游地址或转发任意头。上游固定为用户确认的 HTTPS endpoint（本地测试允许专用 fixture）；验证模型白名单、限制大小/并发/超时，检查认证后才读 body。慢客户端背压到上游，断连取消。不得记录 key、prompt、原始响应或上游凭据。不会替消费者执行模型给出的工具调用。
- **原生会话请求模型是独立路径**。锁定 `ExtHostChatSessions.$invokeChatSessionRequestHandler` 通过 `getLanguageModelForRequest` 获得真实 `LanguageModelChat`（显式被选模型不可用时失败，不回退到默认模型）。需要建立会话所用的 LM inventory / selection、模型 metadata、消息流与取消和 token count 回调，接通对应 `MainThreadLanguageModels` 路径和配置的实际模型提供方。代理持有的 URI/key 不能充当 `ChatRequest.model`。没有模型时显示明确理由；列表型/Webview provider 不受此条件限制。

## 5. 实施顺序与验收闸门

| 阶段 | 交付与出门条件 |
| --- | --- |
| A · 兼容基线 | 锁原包和源码，增加受控扩展探针及原版对照脚本；核对列举/打开、选项和流行为，确认 Codex 使用的 proxy 配置、侧栏与只读编辑器路径。完成有版本的授权和协商，但不提前开放未完成提案。 |
| B · Sessions 与只读编辑器 | 接通清单、惰性激活、旧 provider 与 controller、原生列表、菜单、自定义编辑器和 Tab API。用原包安装后创建、刷新、打开、重开一个实际 Codex 会话；禁用/重启再激活；这是列表兼容，不算内容端验收。 |
| C · 原生内容与模型调用 | 接通内容提供方、真实 request.model、历史、输入、进度和审阅。用同一合成 VSIX 在原版与 AwA.Code 完成新建、resolve、归档、选项回传、已有历史加载、继续 prompt、fork、提交迁移、并发切换与中断。流至少验证内容 RPC 返回前推送、锚点、确认与取消迟到消息。 |
| D · 真实代理与最终准入 | 用受控 SSE 后端验证无 provider、可用性翻转、startup 错误、两个客户端隔离、错误 key、断流、超限、撤销和重领；再在显式授权的真实账户/后端验证 Codex 对话与代理推理路径，记录 OpenAI 登录与代理模式各自的结果，不把其中一条算成另一条。发布开关只在对应能力验收后打开。 |

测试分层：Core 单测（权限与重复注册、URI 与冲突、取消/队列、旧快照迁移）、协议测试（对照 actor 清单、DTO round trip、旧桥降级、信任和 generation 失效）、真实宿主探针（`AWACODE_RUN_REAL_HOST_TESTS=1`）、正式 Workbench 与真实 VSIX 的对照。原版与 AwA.Code 都用隔离 profile 和测试工作区。测试所有者身份不匹配、跨窗口串线、终止后迟到的数据、信任撤销和宿主崩溃；测试日志不得存凭据或非测试会话正文。macOS/Windows/Linux 各做原生 UI 和 loopback 集成；未得到第三方对应平台的原包证据则单列未验证，不由 macOS 推断。按 `awaui-debug` 检查真实 UI，运行完整测试、Release Native AOT/trim analyzer（零警告），检查前后无新增 `node` / `testhost` / proxy 子进程或监听端口。README 与兼容矩阵在拿到实际结果时才更新；版本发布记录用英文。

### 开工前需验证的问题

- **商业后端选择**：默认设计是可配置的 Responses 后端，不复用 Copilot 授权。如果产品要求原样接通 GitHub Copilot 额度，应单独冻结提供方版本、准入、授权和官方兼容验证，不能用请求转发模仿登录。锁定包已通过同包测试选择第三方注册的代理并显示 fixture 回复；此结论不覆盖真实上游账号、模型准入或其他 Codex 版本。
- **原版实际行为**：锁定版 anchor resolve 一处入口是空实现，其他悬而未决的行为应以 snapshot 探针和上游测试为准。对有明确 API 语义的地方实现可验证的处理；若与锁定版有意不同，记在兼容报告。对不受理的编辑或工具操作明确拒绝，不转成“成功”的文本提示。

[session-dts]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vscode-dts/vscode.proposed.chatSessionsProvider.d.ts
[proxy-dts]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vscode-dts/vscode.proposed.languageModelProxy.d.ts
[private-dts]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vscode-dts/vscode.proposed.chatParticipantPrivate.d.ts
[session-workbench]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/contrib/chat/browser/chatSessions/chatSessions.contribution.ts
[api]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/common/extHost.api.impl.ts
[protocol]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/common/extHost.protocol.ts
[ext-sessions]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/common/extHostChatSessions.ts
[main-sessions]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/browser/mainThreadChatSessions.ts
[ext-lm]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/common/extHostLanguageModels.ts
[proposals]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/services/extensions/common/extensionsProposedApi.ts
[proxy-contrib]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/extensions/copilot/src/extension/externalAgents/vscode-node/lmProxyContrib.ts
[proxy-provider]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/extensions/copilot/src/extension/externalAgents/node/modelProxyProvider.ts
[proxy-server]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/extensions/copilot/src/extension/externalAgents/node/oaiLanguageModelServer.ts
[custom-editors]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/api/common/extHostCustomEditors.ts
[custom-editor-resolver]: https://github.com/microsoft/vscode/blob/c1c08d4bc39acf595a956a93846b9cd257d466af/src/vs/workbench/contrib/customEditor/browser/customEditors.ts
