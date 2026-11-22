# OrbytideUI 项目规划

> 基线：`desktop/prototype`（新增 `DataRoot/FeatureFlags/InstanceChannel/CrashReporter/ChildProcesses/Diagnostics/TokenBudget/RequestLedger` 八个文件）+ `web/index.html`。
> 可运行产物：`publish/current/OrbytideUI.exe`（固定目录；旧 `tryN` 模式用 `launch-fresh.ps1 -Fresh`）。
> **M1 已完成，执行细节见 `PLAN_EXEC.md` 0.1 节。**

## 0. 已交付（不用再做）

| 项 | 位置 |
| --- | --- |
| 提示词英文化 + VS Code 式行为约定 | `prompts/system.md`（后续由你维护） |
| 对话模式身份注入（修 Kiro） | `prompts/identity.md` + `AgentPrompt.Identity()` |
| 工具异常结构化 | `WorkspaceFileService.Describe()` |
| 观测文本英文化 | `AgentContext` + 压缩请求 |

## 1. 原则

1. **不动工具协议**：`read_file / write_file / create_file / grep_search / list_dir / run_terminal_command` 及其参数名冻结。
2. **不再用改名绕锁**：一切"打不开"的问题在进程与安装层解决，`launch-fresh.ps1` 降级为调试工具。
3. **不加新功能面**：M1、M2 期间只做减法与加固，代理/VPN、协同、插件这类一律排队。
4. **每个任务自带验收**：能跑的命令 + 能看到的界面变化，否则不算完成。

---

## 2. M1 · 可信（先把"能稳定用"做出来）

| 编号 | 任务 | 触点 | 验收 | 量 |
| --- | --- | --- | --- | --- |
| P0-1 | **单实例互斥**：`Global\OrbytideUI.<dataRoot 哈希>`，重复启动激活已有窗口（Named Pipe 喊一次 `app.activate`），拿不到锁就退出 | `App.xaml.cs`、`MainWindow`、`ProcessJob` | 连续双击 5 次只有一个进程、窗口只弹一次 | S |
| P0-2 | **启动自检**：对 `dataRoot / Desktop / Documents` 各写一次探针，结果写日志 + `diagnostics.state` 事件，设置页新增「诊断」块（可写 / 被拒 / 原因） | `App.xaml.cs`、`MainWindow`、`web/index.html` | 桌面被拒时界面直接显示"桌面不可写"，而不是等 Agent 撞墙 | S |
| P0-3 | **空气泡清理**：`chat.done` 时若无可见正文，删掉气泡并静默重试一次；chat 模式同样生效 | `MainWindow.SendChatCoreAsync`、`web` 的 `dropEmptyBubble()` | 断流/空回合不再留灰框，最多一次重试 | S |
| P0-4 | **上下文预算回落**：`maxInputTokens<=0` 时按 32k 估算并在 UI 标注"元数据缺失"；`charBudget` 改为由 token 估算推导（中英分别计权） | `MainWindow`、`AgentPrompt` 调用处、`web` 的 `contextChip` | 胶囊显示百分比而不是裸数字；不同模型切换后预算变化合理 | M |
| P0-5 | **成本接通**：`chat.usage` 一律带 `costUsd`（`CalculateCost` 已有），价格缺失显示"未定价"而非 `$0` | `MainWindow`、`web` 的 `totals` | 用一次付费模型后底部显示非零金额 | S |

**退出标准**：安装到干净账户，双击即用；连续崩溃重启不再需要改名；设置页能回答"我为什么写不进桌面"。

---

## 3. M2 · 像 Agent（这是质量分水岭）

| 编号 | 任务 | 触点 | 验收 | 量 |
| --- | --- | --- | --- | --- |
| P1-1 | **AgentContext 改标准三段式**：`system → user(task) → assistant(tool_calls) → tool(result) → …`，不再用 N 条 `user` 假装观测；token 估算替换字符预算；压缩保留"计划 + 结论"而非首行 | `AgentContext.cs`、`OpenAiCompatibleClient` | 同一任务 20 步的输入 token 降 30%+；模型不再重复已完成操作 | M |
| P1-2 | **拆 MainWindow**：`IpcRouter`（`Dictionary<string, Func<JsonElement,Task>>`）+ `ChatPipeline` / `ToolRuntime` / `IdeBridge` / `AnythingBridge` / `ProxyBridge` / `SettingsBridge` | `MainWindow.xaml.cs`（2,951 行 → 目标 <400） | 新增一个事件只改一个文件；编译时间不退化 | L |
| P1-3 | **IPC 契约**：`Ipc/Contracts.cs` 定义 record，构建时生成 `web/events.d.ts`；前端装一个开发期 `expectHandler()` 校验 | 新增 `Ipc/`、`web/` | 后端改名前端构建即报错 | M |
| P1-4 | **会话管理**：`SessionStore` 支持改名 / 删除 / 归档 / 全文搜索；左栏 hover 操作 + 搜索框；目录名 `yyyy-MM-dd HH-mm-ss-<slug>` | `SessionStore.cs`、`web` 左栏 | 50 条历史里 2 秒内找到某次对话；删除同步清 `history` 与目录 | M |
| P1-5 | **权限能力位**：`ToolPermissions`（WorkspaceWrite / ProfileWrite / Terminal / Network），默认只开 WorkspaceWrite；越权时前端弹确认卡（`tool.confirm`）再执行 | `WorkspaceFileService`、`MainWindow`、`web` | 默认无法写桌面；授权后能写；授权按会话记忆 | M |
| P1-6 | **前端拆分 + 消毒**：`web/app.js` / `md.js` / `panels/*.js`；`renderMarkdown` 出口统一过白名单消毒，`innerHTML` 收敛到 `mount()`；或把回答放进 `sandbox iframe` | `web/index.html`（2,899 行） | 模型输出 `<img onerror>` 不执行；单文件不再>500 行 | L |

**退出标准**：Agent 处理"读 5 个文件 + 改 3 个 + 跑测试"这类任务不崩、不空回、不乱改；任何文件写入都经过权限判断。

---

## 4. M3 · 能长（工程化）

| 编号 | 任务 | 验收 | 量 |
| --- | --- | --- | --- |
| P2-1 | **代理栈剥离**：`SingBoxManager / ProxyModels / ProxyStore / SystemProxy`（3,086 行，占 24%）改为可选组件，按需下载 | 主安装包体积下降，未装组件时设置页无残留入口 | L |
| P2-2 | **测试矩阵**：`AgentToolsProbe`（已有 11 项）+ `SessionStore` + `AgentContext` + `ToolPermissions` 四套，接进 `.vscode/tasks.json` 的 `test` | 一条命令跑完全部，CI 可用 | M |
| P2-3 | **安装器**：Inno Setup 单文件安装，WebView2 profile 落 `LocalAppData`，卸载清缓存 | 干净机装完即可用，卸载无残留 | M |
| P2-4 | **日志中心**：日志集中到 `dataRoot/logs/app.log`（按天轮转），崩溃 dump 进 `dataRoot/crash`，界面加「打开日志目录」 | 用户报问题只需发一个文件夹 | S |

---

## 5. 顺序与依赖

```
M1（P0-1 → P0-2 → P0-3 → P0-5 → P0-4）
        └── 稳定之后才谈 M2
M2（P1-1 → P1-5 → P1-4 → P1-2 → P1-3 → P1-6）
        └── P1-2 是拆分，P1-3 依赖拆分完成；P1-6 最后做，避免和拆分撞车
M3（P2-2 随 M2 并行 → P2-4 → P2-1 → P2-3）
```

- **P0-1 必须第一个做**：它是过去所有"僵尸 / 改名 / 目录锁"事故的根因，做完这批 bug 不会再回来。
- **P1-1 仅次于它**：上下文格式决定 Agent 智商上限，改一次全链路受益。
- **P2-1（代理剥离）不要提前**：它是纯减债，不解决任何用户痛点，等主链路稳了再动。

## 6. 每次交付的回归清单

1. 双击新副本 → 只有一个进程、窗口正常；
2. 对话模式问「你是谁」→ 不出现第三方产品名；
3. Agent 模式「把 readme.md 第一行改成 # Hello」→ 先读后写、卡片显示 diff 位置；
4. 「在桌面新建 x.txt」→ 有权限时落盘，无权限时给中文结构化错误；
5. 长回答 → 无 `<tool_call>` 残留、Markdown 正常、可折叠；
6. 设置 → 保存 → 重启 → 服务商与密钥还在；
7. 日志里没有 `Unhandled exception`。

## 7. 本期不做

- 多模态（图片理解已在附件里，但不做视频/音频）；
- 多人协同、云同步、插件市场；
- 自研推理后端；
- 移动端。

## 8. 需要你定的三件事

1. **M1 是否接受"单实例 + 固定安装路径"**——这会终结 `tryN` 工作流，之后升级走覆盖安装；
2. **默认权限**：Agent 默认只能写工作区（安全）还是默认可以写桌面（顺手）；
3. **M2 的拆分节奏**：一次拆完（风险集中但快）还是按 `ChatPipeline → ToolRuntime → 其它` 分三次（稳但慢）。
