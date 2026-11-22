# OrbytideUI

Windows 桌面 AI 工作台：WPF 外壳 + WebView2 前端，自带 Agent 工具循环、加密会话库、本地代理与内置代码工作区。

A Windows desktop shell for chat and agent work: WPF host, WebView2 UI, a tool loop that can actually edit files, an encrypted local session store, and a bundled proxy / knowledge-base / IDE layer. Licence: AGPL-3.0-only.

> 状态：原型仍在迭代——M1（可信性）与 M2（Agent 化）已完成大部分，`prototype\PLAN_EXEC.md` 有逐条落地记录，`prototype\ROADMAP.md` 是路线图。

```
desktop\
├─ prototype\     应用本体（WPF + WebView2，自包含 .NET 8）
│  ├─ web\        前端（单文件 index.html，下一步拆分）
│  ├─ prompts\    系统提示词（数据，不是代码）
│  ├─ licenses\   随包分发的第三方许可
│  └─ singbox\    sing-box 的许可与说明（二进制不入库）
└─ tools\         无头探针：AgentTools / Session / Web / Instance
```

## 跑起来

需要 .NET 8 SDK；发布是自包含的，运行端不需要装 .NET。

```powershell
dotnet build .\prototype\NativeAssistantPrototype.csproj
dotnet run   --project .\prototype\NativeAssistantPrototype.csproj
.\prototype\launch-fresh.ps1              # 发布到 publish\current 并启动
.\prototype\launch-fresh.ps1 -NoLaunch    # 只发布不启动
```

`launch-fresh.ps1` 把产物镜像到 `prototype\publish\current`（`robocopy /MIR`，保留 `webview2-profile` 与随包 `node.exe`），发布前先关掉占用该目录的旧进程——否则覆盖会因句柄占用半途而废。

## 它现在能做什么

| 能力 | 说明 |
| --- | --- |
| 多服务商聊天 | Ollama、任意 OpenAI 兼容端点（火山方舟、DeepSeek 等），流式输出、停止、重试 |
| Agent 工具循环 | `read_file` / `write_file` / `list_dir` / `run_command` 等，工具名兼容 20 多种别名；模型输出四种协议（fenced JSON、裸 JSON、`<tool_call>`、原生 tool_calls）都能解析 |
| 权限闸门 | 读文件与只读命令（`dir`、`git status`、`dotnet build`…）直接放行；写工作区静默；写桌面 / 文档 / 下载或执行其它命令时弹确认卡，可「总是允许」并随时撤销 |
| 会话管理 | 加密 SQLite 历史库 + `sessions\<时间>-<标题>\` 目录；搜索、行内重命名、归档、两段确认删除（进 `.trash`，7 天后清理） |
| 上下文预算 | CJK 按 1 字≈1 token 计权；模型缺上下文元数据时显式标注「估算」；超阈值自动压缩，保留计划 / 改动文件 / 失败调用 |
| 成本显示 | LiteLLM 价格表同步；未定价显示「未定价」，本机模型显示「本机」，真免费才显示 `$0` |
| 本地代理 | 配置 sing-box、订阅导入、节点测延迟、系统代理开关 |
| 知识库 | 本地 AnythingLLM 进程托管与上传 |
| 内置工作区 | 无品牌 code-server / openvscode-server，可指向已解压目录 |
| 可靠性 | 单实例 + 窗口唤醒、Job Object 回收子进程、四类异常落盘、启动自检（数据目录 / 桌面 / 文档 / 工作区） |

## 结构

`MainWindow` 是一个 `partial class`，按职责切成多个文件，私有成员互相可见，没有引入接口或容器：

| 文件 | 职责 |
| --- | --- |
| `MainWindow.xaml.cs` | 字段、构造、窗口生命周期、WebView2 宿主、诊断、`Send` / `Post`、导出 |
| `IpcRouter.cs` | 唯一的 `WebMessageReceived` switch，新增命令只改这一处 |
| `ChatPipeline.cs` | 发送、流式、重试、压缩、`chat.done` 收尾、成本 |
| `ToolRuntime.cs` | 工具审批闸门与确认卡数据 |
| `AgentContext.cs` | 三段式上下文（assistant 原文 + `<tool_response>`）与压缩 |
| `SessionBridge.cs` / `SessionStore.cs` | 会话索引、加密库、增删改查 |
| `SettingsBridge.cs` / `ChatSettings*.cs` | 服务商与模型、设置载荷、DPAPI + AES-GCM 存储 |
| `ProxyBridge.cs` / `SingBoxManager.cs` | 代理配置、订阅、sing-box 进程 |
| `IdeBridge.cs` / `IdeServer.cs` | 内置代码工作区 |
| `WorkspaceBridge.cs` / `WorkspaceFileService.cs` | 会话工作区、附件、工具执行 |
| `web\index.html` | 前端单文件（骨架 + 样式 + 逻辑），下一步拆成多文件 |

数据都在 `%LocalAppData%\OrbytideUI`（不可写时退回程序目录下的 `app-data`），迁移整个目录即可；源码目录里不落任何用户数据。

## 测试

四个探针都是无头运行，不弹窗、不需要 GPU：

```powershell
dotnet run --project .\tools\AgentToolsProbe   # 工具解析、权限、上下文、成本（65 项）
dotnet run --project .\tools\SessionProbe      # 会话索引、迁移、回收站、搜索（48 项）
node .\tools\WebProbe\probe.mjs                # 前端渲染、消毒、确认卡、会话列表（66 项，先 npm i）
dotnet run --project .\tools\InstanceProbe     # 单实例：hold / signal / steal
```

前端探针用 jsdom 直接加载 `prototype\web\index.html`，断言的是真实 DOM 与真实 `postMessage` 载荷。

## 可选组件（不进仓库）

| 组件 | 用途 | 缺失时 |
| --- | --- | --- |
| `prototype\singbox\sing-box.exe` + `libcronet.dll` | 本地代理 | 入口显示「未安装」，其它功能不受影响 |
| `node.exe` | AnythingLLM / code-server | 知识库与内置 IDE 不可用 |
| `code-server` / `openvscode-server` | 内置工作区 | 设置里可指向已解压目录，或直接不用 |

单文件 80 MB 以上，体积原因不提交，`.gitignore` 已排除。sing-box 从 [上游 releases](https://github.com/SagerNet/sing-box/releases) 取，node 用 22.x。

## 许可

**AGPL-3.0-only**：全文见 [LICENSE](LICENSE)。修改再分发须保留版权声明并以同一许可证提供源码；把它作为网络服务提供时，须按第 13 条向使用者提供对应源码。

随包运行的外部组件各自保留原许可，逐版本对照表见 [prototype/licenses/README.md](prototype/licenses/README.md)：.NET 运行时与 WPF（MIT）、WebView2 SDK（Microsoft）、Node.js（MIT）、sing-box（GPL-3.0）、AnythingLLM（MIT）、SQLite / PdfPig（Apache-2.0 / 公有领域）。不随包分发的参考项目单独记在 [prototype/licenses/REFERENCED-PROJECTS.md](prototype/licenses/REFERENCED-PROJECTS.md)。
