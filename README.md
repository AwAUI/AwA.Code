<p>
  <img src="assets/app-icon.png" alt="AwA.Code Logo" width="72" height="72" />
</p>

# AwA.Code

使用 AwAUI 和 AwA.Arc 的原生桌面代码编辑器。需要 .NET 11 SDK。AwAUI 默认使用与本项目同级的源码目录；AwA.Arc 通过 NuGet `AwAUI.Arc.*` 包引用。测试内置 `ArcTestHost`，不再依赖同级 Arc 源码目录。

在 AwA.Code 根目录执行：

```sh
dotnet run --project src/AwA.Code.Desktop -- "$PWD"
dotnet test AwA.Code.slnx
```

第一个位置参数可传目录或现有文件的绝对路径。传文件时直接打开它，并把所在目录作为工作区。可附加 `--software` 使用软件渲染。

## 快捷键

| macOS | Windows / Linux | 操作 |
| --- | --- | --- |
| Cmd+O | Ctrl+O | 打开文件 |
| Cmd+P | Ctrl+P | 按文件名搜索，回车打开第一项 |
| Cmd+S | Ctrl+S | 保存当前文件 |
| Cmd+W | Ctrl+W | 关闭当前标签 |
| Cmd+B | Ctrl+B | 显示或隐藏主侧栏 |
| F1 或 Cmd+Shift+P | F1 或 Ctrl+Shift+P | 打开命令面板；输入筛选，上下键选择，回车执行，Esc 取消 |
| `Cmd+\` | `Ctrl+\` | 向右拆分当前编辑器 |
| Cmd+1 / Cmd+2 | Ctrl+1 / Ctrl+2 | 切换编辑器组 |

打开文件夹和刷新目录可使用资源管理器顶部按钮。文件名搜索跳过 `.git`、`bin`、`obj`、`node_modules` 和链接项，最多显示 200 个匹配文件。

## 文件范围

正式版直接读写本地文件。支持不超过 4 MiB 的 UTF-8（含或不含 BOM）、带 BOM 的 UTF-16 LE/BE 文本，保留 LF 或 CRLF。二进制、混合行尾、仅 CR 行尾、链接文件和不支持的编码会报错，不会自动转换。保存时重新比对磁盘内容；如发现外部改动，单文件保存会打开只读差异对比，编辑内容保留在原标签中。此时需要手动处理冲突，没有自动合并或强制覆盖功能。

未保存内容只在内存中，关闭最后一个视图时可选择保存、放弃或取消；尚无崩溃恢复。

## 分屏

本版依赖 NuGet `AwAUI.Arc.Editor*` 包中的 `EditorDocument` 接口。用标签栏右侧按钮向右或向下拆分当前文件；两个视图共享文本、撤销历史和保存状态，光标与滚动独立。拖动中间的分隔线调整大小。

当前最多两个组。只有一个组时，拖标签到编辑区四周可以创建新组：多个标签时移动该标签，只剩一个标签时创建同文档的第二视图。已有两组时，拖到另一个组会移动标签；最后一个标签移走后空组自动收起。命令面板可切换左右或上下布局。
