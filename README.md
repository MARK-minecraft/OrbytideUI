# OrbytideUI

Windows 桌面 AI 工作台：WPF 外壳 + WebView2 前端，自带 Agent 工具循环、加密会话库、本地代理与内置代码工作区。

A Windows desktop shell for chat and agent work: WPF host, WebView2 UI, a tool loop that can actually edit files, an encrypted local session store, and a bundled proxy / knowledge-base / IDE layer. Licence: AGPL-3.0-only.

> 状态：M1（可信性）、M2（Agent 化）、M3（可增长：测试矩阵 / 日志中心 / 安装器 / 可选代理）代码均已落地。`prototype\PLAN_EXEC.md` 有逐条落地记录，`prototype\ROADMAP.md` 是路线图。

```
desktop\
├─ prototype\     应用本体（WPF + WebView2，自包含 .NET 8）
│  ├─ Ipc\        桥接契约（Contracts.cs，唯一真源）
│  ├─ web\        前端骨架 + js\ + styles\ + 生成的 ipc.generated.js
│  ├─ prompts\    系统提示词（数据，不是代码）
│  ├─ licenses\   随包分发的第三方许可
│  └─ singbox\    sing-box 的许可与说明（二进制不入库）
├─ extensions\
│  └─ proxy\      可选代理栈源码（sing-box / 配置 / 系统代理，仍编译进主程序）
├─ services\
│  └─ anythingllm\ 内置无头 AnythingLLM server + collector（源码/锁文件/补丁，不含前端）
├─ installer\     Inno Setup 脚本与编译入口
└─ tools\         无头探针：Ipc / AgentTools / Session / Log / Proxy / Web / Instance，外加 IpcGen 与 run-tests.ps1
```

## 跑起来

需要 .NET 8 SDK；发布是自包含的，运行端不需要装 .NET。知识引擎首次准备还需要 Node 18.12.1+ 与 Yarn 1.x；它的依赖和 Prisma 引擎不进 Git。

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
.\services\anythingllm\prepare.ps1              # 冻结安装 server/collector 生产依赖
.\tools\smoke-headless.ps1                      # 临时数据 + 临时端口的无头冒烟

dotnet build .\prototype\NativeAssistantPrototype.csproj
dotnet run   --project .\prototype\NativeAssistantPrototype.csproj
.\prototype\launch-fresh.ps1              # 发布到 publish\current 并启动
.\prototype\launch-fresh.ps1 -NoLaunch    # 只发布不启动
.\prototype\publish-stage.ps1 -Name stageNN [-Probe]   # 交付级 stage 产物（见下）
.\prototype\publish-core.ps1              # 另出一份不带 sing-box 的核心包（publish\core，小 34%）
.\installer\build-installer.ps1 -Check    # 校验安装器脚本；去掉 -Check 则编译（需 Inno Setup 6.3+）
```

`launch-fresh.ps1` 把产物镜像到 `prototype\publish\current`（`robocopy /MIR`，保留 `webview2-profile` 与随包 `node.exe`），发布前先关掉占用该目录的旧进程——否则覆盖会因句柄占用半途而废。

**stage 交付物一律用 `publish-stage.ps1` 切**，不要手敲 `dotnet publish -o publish\stageNN`：`.NET` 的发布输出里没有知识引擎（`services\anythingllm`）和 `node.exe`，少了它们的知识库只会报「找不到 Node.js」。脚本把四样东西凑齐（发布输出、引擎树、随包 node.exe、WebView2 profile 目录）并自检；`-Probe` 再剥离 PATH 真机启动一次（`--probe-anything`），日志确认引擎确实用的是随包 `node.exe` 才算过。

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
| 知识库 | 仓库内置无头 AnythingLLM server/collector 源码与可复现准备脚本；现有面板仍只托管 server，双进程自动初始化在 03 落地 |
| 内置工作区 | 无品牌 code-server / openvscode-server，可指向已解压目录 |
| 可靠性 | 单实例 + 窗口唤醒、Job Object 回收子进程、四类异常落盘、启动自检（数据目录 / 桌面 / 文档 / 工作区） |

## 结构

`MainWindow` 是一个 `partial class`，按职责切成多个文件，私有成员互相可见，没有引入接口或容器：

| 文件 | 职责 |
| --- | --- |
| `MainWindow.xaml.cs` | 字段、构造、窗口生命周期、WebView2 宿主、诊断、`Send` / `Post`、导出 |
| `IpcRouter.cs` | 唯一的 `WebMessageReceived` switch，新增命令只改这一处 |
| `Ipc\Contracts.cs` | 桥接词汇表：63 个事件 + 67 个命令，名称、方向、载荷字段 |
| `ChatPipeline.cs` | 发送、流式、重试、压缩、`chat.done` 收尾、成本 |
| `ToolRuntime.cs` | 工具审批闸门与确认卡数据 |
| `AgentContext.cs` | 三段式上下文（assistant 原文 + `<tool_response>`）与压缩 |
| `SessionBridge.cs` / `SessionStore.cs` | 会话索引、加密库、增删改查 |
| `SettingsBridge.cs` / `ChatSettings*.cs` | 服务商与模型、设置载荷、DPAPI + AES-GCM 存储 |
| `ProxyBridge.cs` / `SingBoxManager.cs` | 代理配置、订阅、sing-box 进程 |
| `IdeBridge.cs` / `IdeServer.cs` | 内置代码工作区 |
| `WorkspaceBridge.cs` / `WorkspaceFileService.cs` | 会话工作区、附件、工具执行 |
| `web\index.html` | 前端骨架（130 行）：CSP、DOM、按序加载脚本；样式与逻辑都在外部文件 |
| `web\js\` / `web\js\panels\` | 14 个 classic script，按原执行顺序加载，最大 376 行 |
| `web\styles\` | 4 个样式表 |

数据都在 `%LocalAppData%\OrbytideUI`（不可写时退回程序目录下的 `app-data`），迁移整个目录即可；源码目录里不落任何用户数据。

## 桥接契约

前后端之间 130 个名字写在 `prototype\Ipc\Contracts.cs` 一张表里，`tools\IpcGen` 把它转成两个文件：

- `web\ipc.generated.js` — 名称与字段清单，页面启动时读取，`?debug=1` 下据此区分「宿主发了未声明的名字」与「页面没接住已声明的名字」
- `web\ipc.d.ts` — 同样的信息写成 TypeScript 类型，将来前端迁 TS 时直接用

改契约的顺序是：先改 `Contracts.cs`，再 `dotnet run --project .\tools\IpcGen`，然后写代码。`tools\IpcProbe` 会核对四个来源——源码里的 `Send`/`Post`、`IpcRouter` 的 `case`、页面的 `case`、生成文件——任何一边对不上就失败，所以漏改会被测出来而不是上线上才发现。

## 前端与 CSP

`web\index.html` 只剩骨架。逻辑按原执行顺序拆进 `web\js\`：`core`（状态、消毒）、`models`、`status`、`md`、`chat`、`bridge`（消息分发按职责再拆到 `bridge-work.js` 与 `panels/messages.js`），以及 `panels\` 下的设置、代理、历史；样式在 `web\styles\`。

全部是 classic script（不是 ES module），沿用原来的全局作用域语义，所以拆分只改文件位置，不改代码行为。页面带 `Content-Security-Policy`：`script-src 'self'`，没有 `unsafe-inline` / `unsafe-eval`，`object-src` / `frame-src` 为 `none`。`style-src` 仍保留 `unsafe-inline`——动态生成的 Markdown 与列表模板里有约 90 处行内 `style`，要彻底去掉得把模板改成 `class` + CSS 变量，属于后续工作。

## 日志与代理

运行日志、每次启动的独立日志和崩溃报告都在 `%LocalAppData%\OrbytideUI\logs`（设置页「打开日志目录」直接打开这里），7 天自动轮转；旧版 `<dataRoot>\crash` 里的报告启动时自动搬过来。

代理栈源码在 `extensions\proxy\`，但 `sing-box.exe` 是可选二进制。`publish-core.ps1` 产出的包不带它（257 MB → 170 MB，**小 34%**）：宿主不再启动代理、不碰系统代理设置，页面隐藏网络面板和「代理」入口，命令一律回真实状态而不是报错。完整包行为不变。

## 安装器

`installer\OrbytideUI.iss` 是 per-user 安装器：固定装到 `%LocalAppData%\Programs\OrbytideUI`，`AppMutex` 与单实例互斥量同名（升级时先关旧实例），不覆盖 `webview2-profile`。检测 WebView2 Evergreen 注册表项；缺失时下载官方引导程序静默安装，下载失败则打开下载页而不是装出跑不起来的应用。核心包缺少 `sing-box.exe` 时安装脚本自动跳过该目录。

本机没有 Inno Setup，脚本只能做 `-Check` 结构校验；编译需要 **Inno Setup 6.3+**（`winget install --id JRSoftware.InnoSetup -e`）。

## 测试

```powershell
.\tools\run-tests.ps1            # 全部，约 20 秒，255 项
.\tools\run-tests.ps1 -Quiet     # 只看汇总表
.\tools\run-tests.ps1 -Only IpcProbe,WebProbe
```

七个步骤都是无头运行，不弹窗、不需要 GPU：

| 步骤 | 内容 |
| --- | --- |
| `IpcGen --check` | 生成文件是否与契约表同步 |
| `IpcProbe`（28 项） | 名称与字段在四个来源之间是否一致；拆文件与 CSP 断言 |
| `AgentToolsProbe`（65 项） | 工具解析、权限闸门、上下文压缩、token 预算、请求台账、成本 |
| `SessionProbe`（48 项） | 会话索引、旧索引迁移、回收站、重名、搜索性能 |
| `LogProbe`（22 项） | 单日志目录、7 天轮转、崩溃同目录、旧报告迁移 |
| `ProxyProbe`（4 项） | 按二进制而非源码判断代理扩展是否可用 |
| `WebProbe`（88 项） | jsdom 里按序跑真实脚本：消毒、渲染、确认卡、会话列表、IPC 契约、CSP、可选代理 UI |

`InstanceProbe` 需要真实互斥量，单独跑：`dotnet run --project .\tools\InstanceProbe -- hold|signal|steal`。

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
