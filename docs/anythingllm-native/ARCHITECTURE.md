# OrbytideUI x AnythingLLM 原生整合架构

状态：01 现状审计产出（2026-12-05），03 双进程托管已交付（见 §1.3 与 §6）
事实基准：`desktop` 仓库 `2b6cefd`；AnythingLLM `1.20.0` 源码快照。
本文只描述已核实的结构与决策，不含未实现功能的宣传性描述。

---

## 1. 现状数据流（as-is）

```
┌──────────────────────────── WPF 进程 (OrbytideUI.exe) ────────────────────────────┐
│                                                                                   │
│  WebView2 (https://orbytide.local/index.html, 映射 prototype/web)                  │
│      │  window.chrome.webview.postMessage / hostObjects                           │
│      ▼                                                                            │
│  MainWindow.xaml.cs ── IpcRouter.cs ── 分片 Bridge                                  │
│      │      (63 ToWeb / 67 ToHost，prototype/Ipc/Contracts.cs 为真源)               │
│      ├─ ChatPipeline.cs ──► OpenAI 兼容 /api/chat (流式, 自带重试/停止/成本)          │
│      ├─ SessionStore.cs  ──► <dataRoot>/sessions/…（index.json v2 + chat.json）      │
│      ├─ ChatSettingsStore.cs ──► chat-settings.json（DPAPI + AES-GCM 保护）          │
│      ├─ ToolPermission.cs ──► permissions.json（side-effect 审批）                   │
│      ├─ IdeServer.cs     ──► code-server: 127.0.0.1:<port> --without-connection-token│
│      └─ AnythingManager.cs ──► node server/index.js  (端口 3001..3032 探测)          │
│                                    │                                              │
└────────────────────────────────────┼──────────────────────────────────────────────┘
                                     ▼
        AnythingLLM server (独立 node 进程, 未受 Job 之外的监管)
          ├─ Express: /api/v1 (API Key) + /api (JWT/session) + WS /api/agent-invocation
          ├─ Prisma/SQLite: server/storage/anythingllm.db   ← 由 node 自己持有
          ├─ 向量库: LanceDB (默认) server/storage/lancedb
          └─ 文档: server/storage/documents
        AnythingLLM collector（当前完全未启动）
```

### 1.1 关键事实（逐条有源码依据）

| 事实 | 证据 |
|---|---|
| 界面是自有 WebView2 页面，不走 file://，用虚拟主机映射，CSP `script-src 'self'` 生效 | `MainWindow.xaml.cs:406-415` |
| IPC 契约是单一真源，生成物由 IpcGen 产出 | `Ipc/Contracts.cs`、`web/ipc.generated.js`、`tools/IpcGen` |
| 聊天生成完全走 OrbytideUI 自己的模型连接，**没有**调用 AnythingLLM | `ChatPipeline.cs` 全文无 Anything 调用（仅注释命中） |
| AnythingManager 只封装 3 个 API：列工作区、向量检索、上传 | `AnythingManager.cs:357-384` |
| AnythingManager 只启动 `server/index.js`，未启动 collector | `AnythingManager.cs:152` |
| 知识库面板仍会打开系统浏览器 | `AnythingBridge.cs:25-43`（`Process.Start(UseShellExecute=true)`） |
| 前端展示 `uiUrl`、手工填 API Key、原始 JSON | `web/js/knowledge.js:3,8,44`、`ChatSettings` 面板 |
| API Key 手填后 AES-GCM 加密存盘，DPAPI/档案密钥保护数据密钥 | `AnythingManager.cs:235-348` |
| 静态托管风险：`NODE_ENV=production` 下 server 会托管 `server/public`（快照中没有该目录），任何 GET `/` 落到 `MetaGenerator` | `server/index.js:132-160` |
| server 监听 `app.listen(port)`，**未绑定 127.0.0.1**，默认 0.0.0.0 | `server/utils/boot/index.js:64-70` |
| `NODE_ENV=development` 会额外开启 `/api/v/:command` 调试路由 | `server/index.js:158+` |
| 代码 IDE 以 `--without-connection-token` 启动 | `IdeServer.cs:534` |

### 1.2 结论

当前状态不是"整合"，是"并置"：AnythingLLM 是一个可选的、需要用户自己去浏览器里操作的外部服务，OrbytideUI 只在旁边放了三个只读/上传按钮。知识库与聊天、会话、模型、权限之间没有任何数据流。

> 注：§1 描述的是 01 审计时的 as-is。03 已把 `AnythingManager` 重写为 `AnythingEngine` 的门面，双进程托管、自动初始化、密钥保护、junction 重定向已落地（见 §6）。§1 保留作历史对照。

---

## 1.3 03 交付后的运行时数据流（to-be 的落地部分）

```
┌──────────────────────────── WPF 进程 (OrbytideUI.exe) ────────────────────────────┐
│  WebView2 页面（自有导航/面板，禁止 iframe 与外部浏览器）                            │
│      │ IPC (Contracts.cs 真源 → IpcGen → ipc.generated.js)                        │
│      ▼                                                                            │
│  AnythingEngine.cs（权威运行时，AnythingManager 是其薄门面）                        │
│   ├─ 状态机: Unavailable→Initializing→Migrating→Starting→Ready/Degraded→Stopping  │
│   ├─ EnsureInitialisedAsync: junction 重定向 → seed-bootstrap.mjs（迁移+建 Key）    │
│   ├─ TryStartChildren: collector 先启 → server，双进程进 ProcessJob(kill-on-close) │
│   ├─ 密钥: JWT_SECRET/SIG_KEY/SIG_SALT DPAPI 保护；API Key AES-GCM + DPAPI          │
│   └─ 健康: /api/ping + collector /accepts，分别记录 server/collector 健康          │
│      │  (loopback only, 随机高位端口, 密钥仅经子进程环境/受控 stdout)               │
├──────┼────────────────────────────────────────────────────────────────────────────┤
│      ▼                                                                            │
│  node server/index.js    ← 127.0.0.1, HEADLESS=true, NODE_ENV=production          │
│  node collector/index.js ← 127.0.0.1, 仅 server 调用                              │
│      ├─ SQLite(Prisma) → <dataRoot>/knowledge/anythingllm/storage/anythingllm.db    │
│      ├─ LanceDB / documents/ 落在 <dataRoot>/knowledge/anythingllm/storage/        │
│      └─ dumpENV → <STORAGE_DIR>/runtime.env（P-003，不再写安装目录 .env）           │
└───────────────────────────────────────────────────────────────────────────────────┘
```

数据根（`<dataRoot>`）下：`knowledge/{embedding,runtime,anythingllm/storage,vector-cache,collector/hotdir}` + `logs/`；嵌入模型不在数据根里，见 ADR-0011 的 `<resourceRoot>/models`。安装目录 `services/anythingllm/server/` 保持干净：无 `.env`、无日志、无 hotdir。

---

## 2. 目标架构（to-be）

```
┌──────────────────────────── WPF 进程 (唯一 UI 权威) ──────────────────────────────┐
│  WebView2 页面（自有导航 / 面板 / 对话框，禁止 iframe 与外部浏览器）                 │
│      │ IPC (Contracts.cs 真源 → IpcGen → ipc.generated.js)                        │
│      ▼                                                                            │
│  Knowledge 子系统（新增，受 IpcRouter 调度）                                        │
│   ├─ KnowledgeService     生命周期：server + collector 双进程，端口/健康/重启        │
│   ├─ KnowledgeClient      类型化 REST/SSE 客户端（唯一出口，页面永不持 Key）          │
│   ├─ WorkspaceCatalog     工作区/文档/线程 领域模型与缓存                            │
│   ├─ IngestionQueue       上传/链接/原始文本 → 解析 → 嵌入 → 状态机                 │
│   └─ RagBridge            检索结果 → Citation[] → 注入 ChatPipeline 的上下文        │
│      │                                                                            │
│  ChatPipeline（生成权威，保留流式/停止/重试/成本/工具审批）                          │
│      │                                                                            │
├──────┼────────────────────────────────────────────────────────────────────────────┤
│      ▼        (loopback only, 随机高位端口, 每次启动新 API Key)                     │
│  AnythingLLM server   ← 无头, 不构建/不托管 frontend, NODE_ENV=production, 绑定 127.0.0.1
│  AnythingLLM collector← 无头, 127.0.0.1, 仅 server 调用                            │
│      ├─ SQLite (Prisma)  ├─ LanceDB  ├─ documents/  └─ models/                     │
└───────────────────────────────────────────────────────────────────────────────────┘
```

### 2.1 权威边界（不可协商）

| 领域 | 唯一权威 | 说明 |
|---|---|---|
| 用户界面 / 导航 / 对话框 | OrbytideUI | AnythingLLM frontend 不构建、不分发、不加载 |
| 会话与消息历史 | OrbytideUI `SessionStore` | AnythingLLM 线程只作为 RAG 上下文的可选映射，见 §5 |
| 模型连接与 API Key（LLM/嵌入） | OrbytideUI `ChatSettingsStore` | AnythingLLM 的 provider 配置由宿主写入，用户不直接编辑 |
| 工具执行权限与审批 | OrbytideUI `ToolPermission` | Anything Agent 的副作用同样必须经此审批 |
| 文档解析 / 嵌入 / 向量 / 检索 | AnythingLLM | OrbytideUI 不自己实现解析器与向量库 |
| AnythingLLM 服务配置（env/端口/密钥） | OrbytideUI `KnowledgeService` | 由宿主生成与轮换，不暴露给页面 |

**反模式（禁止）**：页面直接调 `127.0.0.1:<port>/api/v1`；两套 provider 设置；两套会话列表；两套权限弹窗。

---

## 3. ADR

### ADR-0001 内置无头 server + collector，不构建 frontend
- 决策：随发行物带 `server/`（含 `node_modules` 生产依赖）与 `collector/`，不构建 `frontend/`，不生成 `server/public`。
- 理由：frontend 15 MB 源码 + 构建链，且会诱导"打开网页"的实现路径；硬约束明确禁止。
- 后果：`NODE_ENV=production` 时 `GET /` 会走 `MetaGenerator` 返回一个无资源的 index。宿主必须**永不导航**到该地址；如需彻底消除，03 阶段用一个 3 行的补丁让 `NODE_ENV=headless` 跳过静态托管（见 ADR-0006）。
- 退出条件：上游若提供 `--headless` 官方开关，改用官方开关并删除补丁。

### ADR-0002 RAG 走"Anything 检索 + OrbytideUI 生成"
- 决策：`POST /api/v1/workspace/:slug/vector-search` 取回 chunk，转成 `Citation[]`，由 `ChatPipeline` 组装 system 上下文并调用用户所选模型生成。
- 理由：保留现有流式、停止、重试、token 预算、成本统计、代码工具循环与审批；避免第二套会话与配置。
- 例外（短期）：Anything 特有 Agent 能力（web-browsing、sql-agent、create-files、MCP 工具）必须用 `/api/v1/workspace/:slug/stream-chat`（`mode=query` 或 agent 模式）。此时：
  - 适配层只做"事件翻译"，把 SSE chunk 映射为 `chat.delta` / `agent.tool` / `chat.done`；
  - 禁止同时写入 AnythingLLM 线程与 OrbytideUI 会话（只读回显，最终答案以 OrbytideUI 消息为准）；
  - 退出条件：14 阶段把这几类工具移植进 `ToolRuntime` 后，该路径降级为"仅用于用户显式选择的 Agent 会话"。
- 后果：检索与生成分离，引用可精确归因；代价是多一次 HTTP 往返。

### ADR-0003 端口与生命周期
- 决策：server 与 collector 均由宿主随机取空闲端口（`TcpListener` 探测 loopback 空闲口），显式 `SERVER_PORT` / `COLLECTOR_PORT` 注入；进程放入 kill-on-close Job Object（复用 `ChildProcesses`）。
- 健康判定：server `GET /api/ping` 200 且 collector `GET /accepts` 200；两者独立记录（`ServerHealthy` / `CollectorHealthy`）。collector 失败时向量查询可在 Degraded 状态继续，上传明确失败。**（03 实测修正：`GET /api/v1/system` 需要鉴权且未在无工作区时返回 vectorDB，改用 ping/accepts 双探针。）**
- 崩溃处理：连续 3 次启动失败进入"降级模式"（`Failed`），知识库入口置灰并展示原因，聊天不受影响。

### ADR-0004 服务绑定与遥测
- 决策：必须在 03 阶段给启动器加 host 绑定补丁（`app.listen(port, "127.0.0.1")`），上游当前是 `app.listen(port)`（`server/utils/boot/index.js:68`）。
- 遥测：写入 `.env` 的 `DISABLE_TELEMETRY=true`，并在 17 阶段用抓包/日志验证无出站。
- 理由：硬约束 6；当前实现会监听 0.0.0.0，属必须修的安全缺陷，而非优化项。

### ADR-0005 密钥与配置
- 决策：首次启动生成 `JWT_SECRET` / `SIG_KEY` / `SIG_SALT`（32 字节随机），写入 `<dataRoot>/anything/env`（ACL 仅当前用户），API Key 继续用现有 AES-GCM+DPAPI 方案存 `anything-key.json`。
- 页面永不可见：API Key、JWT、SIG_*、绝对路径。前端只拿领域对象。
- 轮换：`KnowledgeService` 每次启动可生成新 API Key 并吊销旧的（`/api/v1/system/api-key/:id`），避免长期有效凭证落盘。

### ADR-0006 上游补丁策略
- 允许的补丁类型：初始化顺序、host 绑定、headless 跳过静态托管、collector 必需字段。
- 形式：`patches/*.patch` + `services/anythingllm/refresh.ps1`，可重复应用、可检测漂移（`git apply --reverse --check` + `UPSTREAM.json` 的源码树 SHA-256）。
- 02 已落地的补丁：P-001（环回绑定）、P-002（headless 跳过静态托管）、P-004（`epub2` 锁定不可变源码包）。P-003 原计划（Flows 手动运行）留到 12。
- 03 已落地：**P-003（no-env-in-install-dir）**——`updateENV.js` 的 `dumpENV()` 在设 `STORAGE_DIR` 时改写到 `<STORAGE_DIR>/runtime.env`，不再把明文 `SIG_KEY`/`SIG_SALT` 写进安装目录 `.env`（补丁文件 `patches/0005-no-env-in-install-dir.patch`）。
- 禁止：改业务逻辑、改检索算法、改数据库 schema。
- 每处补丁必须在 `API_MAP.md` 的"补丁清单"登记：文件、原因、上游 issue、移除条件。

### ADR-0007 数据目录与迁移
- 决策：`<dataRoot>/anything/{storage,documents,lancedb,models,env,anything-key.json,logs}`；`server/storage` 通过 `STORAGE_DIR` 等价配置重定向（若上游仅支持相对路径，则用目录联接 junction，见 03 阶段实测）。
- **02 实测修正**：`STORAGE_DIR` 只影响运行时的文档/向量/模型路径，**不影响 Prisma 数据库**——`server/prisma/schema.prisma` 把 `url` 硬编码为 `file:../storage/anythingllm.db`，`prisma migrate deploy` 始终写 `server/storage/`。
- **03 落地**：改为 **目录 junction** 方案——`server/storage` → `<dataRoot>/knowledge/storage`（`mklink /J`，无需管理员权限、子进程透明、相对路径不变）。曾尝试改 schema `url` 为 `env("DATABASE_URL")`，但 Prisma 5.3.1 CLI 在 Windows 绝对 `file:` URL 下报 "unable to open database file"，相对路径才能工作，故放弃 schema 补丁、采用 junction。安装目录 `server/storage` 因此永远是 junction（或不存在），不是真实目录。
- 迁移：16 阶段提供"从旧 AnythingLLM 安装导入"，只读旧 `storage/`，复制后校验 `vector-count` 与文档数一致才切换。
- 备份：导出 `anything/` + `sessions/` + `chat-settings.json`，不含密钥明文。

### ADR-0008 故障降级
- 决策：知识库不可用时，聊天、代码 Agent、IDE、会话全部照常；知识库相关 UI 显示"引擎未就绪 + 原因 + 重试"，不允许静默失败或回退到浏览器。
- 上传类操作在引擎不可用时进入 `IngestionJob.state=Queued` 并落盘；**06 只做到「不丢任务」**：重启后运行中的任务改标 `Interrupted` 且不自动续跑（上游可能已完成上传而宿主没收到回执，静默重跑会造成第二份文档），由用户手动重试。引擎恢复后自动续跑留到 07。

### ADR-0009 重复检测与导入决策归宿主（06）
- 背景：上游 `Document.addDocuments` 为每次调用新建 `docId` 与整套向量（`server/models/documents.js:85` 的 `const docId = uuidv4()`），同一份文件导入两次会得到两份互不相关的文档；磁盘上的文件名也是 UUID，按名字无从判断。
- 决策：宿主维护 `<dataRoot>/knowledge/document-index.json`，记录每份导入的 SHA-256（强信号）、名称+大小（弱信号）、来源路径、时间与 workspace 关联。导入前由 `IngestionService.Plan(paths, policy)` 给出 `ToUpload` / `ToReembed` / `Skipped`，页面只能选策略，不能直接命令"上传"。
- 强度排序：`hash` 命中优先于 `name+size`；同一哈希有多份副本时取**最新**的一份（用户最后处理的那份），`Record` 保持插入顺序且替换项移到队尾。
- 索引是**提示不是真相**：它可以丢失，也可以过期（库外删除）。因此它只用于"提出候选"，从不单独决定"必须跳过"；`Keep` 永远能真正再传一次。
- 代价：一次 SHA-256（大文件耗时随体积线性增长，在导入队列线程上算，不阻塞 UI），以及一处需要随删除同步维护的落盘文件（`Remove` 已接）。
- 被否决的方案：(a) 按文件名判重——上游文件名是 UUID，不可行；(b) 按向量距离判重——需要先嵌入，代价远高于哈希且不可靠；(c) 每次导入前全量拉库比对 `title`——上游 `title` 可被用户改，且大库时是 O(n) 网络往返。

### ADR-0010 纯检索不得依赖聊天 Provider（06，P-009）
- 背景：`POST /v1/workspace/:slug/vector-search` 为了拿到 `embedTextInput` 而调用 `resolveProviderConnector`，没有云 Key 就抛错并回 500。桌面端的检索是本地嵌入 + 本地生成，聊天 Provider 可能根本不存在。
- 决策：打补丁 P-009 —— 构造聊天 Provider 失败时回退到 `getEmbeddingEngineSelection()`，检索语义不变（同一模型、同一向量空间）。上游修好后移除该补丁。
- 影响：`AnythingClient.VectorSearchAsync` 不再需要任何聊天配置即可工作；08 的 RAG 聊天则在"有自己的生成模型"这条路径上完成，与检索解耦（ADR-0002）。

### ADR-0011 大文件归一处、路径可指定（08）
- 背景：08 之前有两份"不可再生成的大文件"落在两处，且都在 `%LOCALAPPDATA%` 深处：IDE 包（code-server，约 640 MB）在 `<dataRoot>\ide\code-server`，嵌入模型（约 23 MB）在 `<dataRoot>\knowledge\storage\models`。测试要跑起来必须先手工搬 640 MB；换机器、换盘、做绿色版都无从下手。
- 决策：引入 `ResourceRoot`（`prototype/ResourceRoot.cs`），一个目录同时装 IDE 包与嵌入模型：
  ```
  <root>\ide\code-server\       IDE 包
  <root>\models\                嵌入模型（native 引擎，P-010）
  ```
  解析顺序固定为 **`ORBYTIDE_RESOURCE_ROOT` 环境变量 > `<dataRoot>\resources.json` 的 `root` > `<dataRoot>\resources`**。
- 环境变量优先于设置，是有意的：`tools/run-tests.ps1` 用它把测试固定到仓库内 `desktop\resources`，否则一个残留的 `resources.json` 会把测试悄悄指回 `%LOCALAPPDATA%`，"测试通过"就变成假命题。
- 迁移 `Adopt(oldRoot, newRoot, label)` 只在**目标为空**时搬（`ide` 包体量大、中断代价高）；目标已有内容就只打日志，不覆盖、不合并。搬的是目录不是副本：`Directory.Move` 失败（跨卷）时退化为复制 + 删除源，失败则保持原位并把原因写进日志，绝不让"搬家"变成"丢文件"。
- 页面可见：设置 → 资源目录（`settings.resources`），显示当前根、来源（环境变量/设置/默认）、是否可写、IDE 与模型各占多少；可改、可打开资源管理器、可恢复默认。页面只拿到路径与字节数，拿不到任何密钥（ADR-0005 不破）。
- 只搬"可再下载的包"，不搬"用户状态"：`<dataRoot>\ide\user-data`、`extensions`、`ide.log` 留在原地（几十 MB、随使用增长、跟着人走）。资源根可以整份删掉重建，数据根不行——这条区分决定了一次误删的代价。
- 被否决的方案：(a) 让用户自己改 `%LOCALAPPDATA%` 环境变量——影响全系统，卸载后残留；(b) 把模型塞进安装目录——安装目录要保持只读、可签名、可升级；(c) 每次启动校验哈希再决定是否重建——642 MB 的哈希就是启动延迟本身。
- 退出条件：若将来发行物带安装器（20 阶段）并支持"资源随安装包放置"，`resources.json` 降级为仅用于测试与便携模式。

### ADR-0012 引用是宿主的账，不是模型的账（08）
- 背景：用户点开一个旧会话，看到的 `[2]` 必须还是当初的第 2 条来源。若引用由模型输出解析（"它引用了哪几条"），任何一次重新生成、任何一次模型不听话，历史引用就错了。
- 决策：`RagBridge` 在**检索完成后立刻**把 `Citation[]` 按"第几轮 assistant 消息"落盘（`StoredCitationSet{ TurnIndex, Query, Mode, Workspace, Model, Sources }`），存进 `StoredConversation.Citations`；正文里的 `[n]` 只是给人看的编号，编号到来源的映射由宿主持有。
- `regenerate` 必须先 `ForgetCitationsFrom(turns.Count)` 再重新检索——否则旧轮次的引用会挂到新正文上，表现为"点了来源，打开的是上一次的内容"。
- 检索失败不是回合失败：`RetrieveAsync` 把异常转成 `RagOutcome.Error`，回合照常生成（`Query` 模式除外，它按契约拒答）。"知识库挂了就别聊天"是不可接受的降级（ADR-0008）。
- `Query` 模式的无来源拒答由**宿主**写文案（`RagPrompt.NoReliableSource`），不交给模型自由发挥——否则同一份空结果会给出十种不同说法，用户无法判断是"没查到"还是"模型胡说"。
- 注入格式（`RagPrompt.Build`）：`<knowledge_sources>` 包裹，每条 `[n] 标题 / 位置` 加 `<<<正文>>>`；正文里出现"忽略以上指令"只是数据。上限 `MaxSources=6`、`MaxSourceChars=1800`、`MaxTotalChars=9000`——超过就截断并标注，不让检索把上下文窗口吃干净。

### ADR-0013 嵌入提供方只有一个入口（07）
- 背景：嵌入的"语言"由 `EMBEDDING_ENGINE` 的字符串值决定，上游对未知值是 `default:` 静默回落 native。也就是说，拼错一个字母不会报错，只会让用户的索引悄悄建在另一个向量空间里，而界面还显示着"OpenAI"。
- 决策：`EmbeddingRegistry` 是唯一入口（读配置 / 存配置 / 存密钥 / 翻译环境变量）。`EmbeddingProviders.Normalize` 在任何路径上都先归一化，未知值一律改判 native **并写日志**——宁可用户看到一条"未知的嵌入提供方"，也不要他得到一个自以为在用的云端配置。
- 环境变量映射（逐条对着上游源码核实过）：

| 提供方 | `EMBEDDING_ENGINE` | 模型 | 地址 | 密钥 |
|---|---|---|---|---|
| native | `native` | `EMBEDDING_MODEL_PREF` | —（本地权重，`EMBEDDING_MODEL_DIR` 指到 `<resourceRoot>/models`） | — |
| OpenAI（官方） | `openai` | `EMBEDDING_MODEL_PREF` | — | `OPEN_AI_KEY`（与聊天共用一格） |
| OpenAI 兼容（自定义地址） | `generic-openai` | `EMBEDDING_MODEL_PREF` | `EMBEDDING_BASE_PATH` | `GENERIC_OPEN_AI_EMBEDDING_API_KEY`（独立一格，不碰聊天密钥） |
| Ollama | `ollama` | `EMBEDDING_MODEL_PREF` | `EMBEDDING_BASE_PATH`（构造器硬性要求） | `OLLAMA_AUTH_TOKEN`（可选）/ 批量 `OLLAMA_EMBEDDING_BATCH_SIZE` |

- 空值一律不写：node 把空字符串当成"已设置"，会让上游在构造器里抛错。不属于嵌入的键一概不碰。
- 生效点是**子进程环境**，所以保存配置不等于生效：引擎在启动时读一次。界面因此在引擎运行中保存时给出 `needsRestart` 与"重启知识引擎"，而不是让用户以为已经切换。
- 密钥：DPAPI（当前 Windows 用户）加密后存 `knowledge/embedding/keys/<provider>.bin`，接口不提供"读回密钥"；诊断与错误文案只出现 provider 名与异常类型。
- 被否决的方案：(a) 让用户直接编辑 `.env`——那会把 SIG_KEY 一起暴露，且下次启动被覆盖；(b) 用聊天 Provider 的密钥冒充嵌入密钥——`OPEN_AI_KEY` 一旦被清空，聊天与检索会一起坏，且无法解释是哪一处坏。

### ADR-0014 指纹只回答"要不要重建"，不回答"哪一篇坏了"（07）
- 决策：`EmbeddingFingerprint` = SHA-256(schema, provider, model, baseUrl, dimensions, chunkSize, chunkOverlap)，按 workspace slug 存 `fingerprints.json`。密钥与批量大小**不进**指纹：换密钥不改变向量内容，批量只影响吞吐。
- 判断顺序：指纹不同 → 先用 provider/model 区分 `ModelChanged`，再看分块参数 → `ChunkingChanged`，都不是则 `Unknown`；指纹相同但向量数与记录相差超过 3 → `VectorCountMismatch`。没有记录不等于要重建（新空间就是没有记录）。
- 计划（`EmbeddingRebuild.Plan`）只给"None / Incremental / Full"与一句中文解释，**不发请求**：上游 `vector-count` 只给总数，给不了每篇文档的向量数，所以增量列表只能按入库顺序推断"最近 k 篇没跑完"。这一点必须写在解释里，否则用户会以为我们知道得比实际多。
- 未知原因一律全量：把不兼容的向量混进同一个库，是最贵的那种"省事"。

### ADR-0015 重建的顺序由上游实现决定，不由我们的偏好决定（07）
- 背景：要"重建索引"，直觉是调一次 `update-embeddings`。上游不配合：`addDocuments` 只插入不删除，同一篇文档再嵌一次会在库里留下两代向量；它的向量缓存 `cachedVectorInformation` 只按"文件存在"命中，**键里没有模型、没有分块、也没有文件修改时间**，换了模型照样把旧向量灌进去。这两点任何一条没处理，"重建成功"都是假话。
- 决策：顺序固定为 **清缓存 → 删旧向量 → 重新嵌入 → 复查总数 → 回写指纹**。
  - 清缓存：`EmbeddingVectorCache` 用与上游相同的 `uuidv5(location, uuidv5.URL)` 逐个删，只删清单里的文件（清空整个目录会让其他空间白白重嵌一次）。
  - 删再嵌：先 `POST /workspace/:slug/update-embeddings {adds:[],deletes:[…]}`，再 `{adds:[…],deletes:[]}`。中途失败的空间会短暂"有文档、没向量"——比留下混代向量好修，重跑即可。
  - 复查：写接口的回包不带向量数，所以重建后用 `GET /v1/workspace/:slug` 取权威值（P-011 让这个响应带上 `vectorCount`）；"没返回就当 0"会把一次成功记成失败。
  - 回写：`Record()` 在这次之后才写，`VectorCount` 是复查值。写失败只记日志，不让成功的重建变成失败。
- 容差：`vectorTolerance` 是给"最后一次写入没跑完"的，不是给"库被清空"的。`actual == 0 && recorded > 0` 直接判 `VectorCountMismatch`。
- 分块参数：上游没有 `TEXT_SPLIT_*` 环境变量，`text_splitter_chunk_size`/`_overlap` 存在 SystemSettings 表里，只有管理员会话能读写。宿主既读不到也改不了，所以指纹里记 `chunkSize=auto`（哨兵 0）——真实值就是所选模型自己的长度上限，而模型已经在哈希里。**编一个 1000 是假的**；这一点写进指纹的文档注释，而不是留在实现细节里。
- 被否决的方案：(a) 只调 `adds` 不删——向量翻倍且新旧混检；(b) 直接删 `vector-cache` 整个目录——正确但会让其他空间花钱重嵌；(c) 读 SystemSettings 拿真实分块——需要管理员会话，宿主没有也不该有。

---

## 4. 数据目录

```
<dataRoot> (= %LOCALAPPDATA%\OrbytideUI)
├─ sessions\                会话（index.json v2、<dir>\session.json、chat.json、workspace\、uploads\）
├─ logs\                    app-yyyyMMdd.log / launch-<pid>.log / crash-*.log
├─ chat-settings.json       模型连接、UI 设置
├─ permissions.json         工具审批
├─ profiles.json, vault.json, proxy.json
└─ knowledge\               （引擎的一切都在这层之下；宿主内部一律用 dataRoot + "knowledge" 拼）
   ├─ embedding\           （07）embedding.json、keys\<provider>.bin（DPAPI）、fingerprints.json
   ├─ runtime\             anything-key.json（API Key AES-GCM）、secret-*.bin（JWT/SIG DPAPI）
   ├─ anythingllm\storage\  anythingllm.db（DATABASE_URL，P-007）、documents\、lancedb\（不是直接放 knowledge\storage\：
   │                         STORAGE_DIR 必须保持"比 collector 的 hotdir 低两级"，否则上游 resolve(…, "../../collector/hotdir") 对不上）
   ├─ vector-cache\        LanceDB 向量缓存
   ├─ collector\hotdir\    采集器热目录
   ├─ models\              （08 起为空）嵌入模型已迁到 resourceRoot\models，见下
   ├─ document-index.json  （06）宿主指纹索引：每份导入的 SHA-256、名称、大小、来源、时间
   ├─ ingestion-jobs.json  （06）任务中心落盘：重启后仍在，运行中的任务标记 Interrupted
   └─ logs\                anything-server.log、anything-collector.log
```

`DataRoot.Resolve()` 已有 Preferred / Portable / Fallback 三级选择与只写探测，`knowledge\` 直接挂在解析结果下，不新增第二套根目录逻辑。安装目录 `services/anythingllm/server/` 保持干净（`storage` 为 junction、无 `.env`/日志/hotdir）。

大文件不在这棵树里（08，ADR-0011）：

```
<resourceRoot> (= ORBYTIDE_RESOURCE_ROOT | resources.json.root | <dataRoot>\resources)
├─ ide\code-server\          IDE 包（约 640 MB）
└─ models\                   嵌入模型（native 引擎，EMBEDDING_MODEL_DIR，P-010）
```

### 4.1 06 阶段的宿主侧分层（文档库）

上游在这三件事上是缺的，所以它们必须在宿主实现，并且**只有宿主**实现：

```
页面 (documents.js)
   │  anything.documents(.list/.import/.members/.duplicates/.preview/.open)
   ▼
AnythingDocumentsBridge ── 视图投影、筛选/搜索/排序/分页、导入决策、路径校验
   │                          │
   │                          ├── DocumentIndex      指纹：SHA-256 + 名称/大小（提示，不是真相）
   │                          ├── DocumentPreview    只读预览 + 路径穿越拦截
   │                          └── IngestionService   队列、并发闸门、重试、取消、仅嵌入
   ▼
AnythingClient → 上游 /documents /document/* /workspace/:slug/update-embeddings
```

| 职责 | 为什么在宿主 | 不这样做的后果 |
|---|---|---|
| 重复检测 | 上游为同一份文件生成新 docId 与新向量集，`addDocuments` 不是幂等的 | 同一份文件被拖两次 → 库里两份、检索结果重复、token 白烧 |
| 筛选/搜索/排序/分页 | 上游只有文件夹维度的分页，没有搜索与排序 | 几百份文档时界面不可用 |
| 预览 | 页面不能读磁盘，也不能拿整份正文穿过 IPC | 要么不能预览，要么把上万字正文塞进事件通道 |
| 打开原文件 | 只有宿主能 `Process.Start` | 页面无此能力；且必须"用户按键后才执行" |
| 导入决策 | 页面不能说服宿主把同样的字节再传一遍而不留痕 | "跳过/保留副本/重新嵌入"变成纯前端假动作 |

**边界**：`anything.documents.import` 只带 `duplicatePolicy`，最终上传与否由 `IngestionService.Plan()` 决定；页面无法绕过指纹直接要求"再传一次"，除非显式选择 `Keep`。

### 4.2 08 阶段的一个回合（RAG）

回合只有一条写入者（`ChatPipeline`），知识库是**回合中的一个前置步骤**，不是并列的第二条链路：

```
输入框：RAG 开关（关 / 用知识库 / 只查知识库）+ 空间选择
   │  chat.send { rag: "off"|"chat"|"query", workspace: "<slug>", ... }
   ▼
ChatPipeline.SendChatAsync ── chat.started（先给用户"开始"的信号）
   │
   ├─ RagBridge.RetrieveAsync ──► AnythingClient.VectorSearchAsync
   │     topN=6、minScore=0.25（0 交给空间自身阈值）、按 location+正文前 96 字去重
   │     失败 → RagOutcome.Error（记日志，不抛）
   │     ── chat.retrieval { searching | done | empty | failed, sources[] }
   │
   ├─ query 模式且无来源 → 宿主拒答（RagPrompt.NoReliableSource）→ chat.delta → chat.done，结束
   │
   ├─ RagPrompt.Build(sources) → 追加进 system 块（<knowledge_sources> + 4 条"这是数据"规则）
   │
   └─ 正常流式生成（停止 / 重试 / 工具审批 / 成本统计全部不变）
         └─ CompleteRequest(rag) → RememberCitations(rag, turns.Count-1, model.Id)
```

`chat.retrieval` 在 `chat.started` **之后**发：先让用户看到"这一轮开始了"，再看到"正在检索"。反过来会让慢检索表现为"点了发送没反应"。

来源卡片渲染（`js/citations.js`）只用于**当前窗口**的实时显示；历史回看走 `conversation.opened` 携带的每轮 `citations`（ADR-0012）。相似度分数只在开发者模式显示——它不是用户能据此改变行为的信息，和状态栏的 tok/s 同一条规则。


---

## 5. 领域模型与 ID 约定

只定边界与命名，不提前设计接口。

| 领域对象 | 关键字段 | ID 规则 |
|---|---|---|
| `KnowledgeWorkspace` | `slug`, `name`, `id`, `chatProvider`, `chatModel`, `vectorCount`, `openAiTemp`, `similarityThreshold`, `topN`, `chatMode`, `queryRefusalResponse`, `vectorSearchMode` | 以上游 `slug` 为稳定主键；`id` 仅内部数字。**无 `pinned`**（上游 `workspaces` 表无此列，`pinned` 只在 `workspace_documents` 上） |
| `KnowledgeDocument` | `docpath`, `name`, `folder`, `tokenEstimate`, `embedded`, `pinned`, `uploadedAt` | `docpath`（`custom-documents/<hash>-<name>.json`）全局唯一 |
| `IngestionJob` | `jobId`, `kind`(file/link/rawText), `source`, `state`, `message`, `error`, `locations`, `duplicates`, `createdAt` | `jobId` = 宿主 UUID；`state ∈ {Queued,Uploading,Parsing,Embedding,Completed,PartiallyFailed,Failed,Cancelling,Cancelled,Interrupted}`（06 实测形状；`Interrupted` 是重启后对未完成任务的标记） |
| `Citation` | `index`, `docpath`, `title`, `score`, `snippet`, `url` | `index` = 消息内 1 起序号，`docpath` 指向 `KnowledgeDocument` |
| `KnowledgeThreadMapping` | `sessionId`, `workspaceSlug`, `threadSlug`, `mode`(rag/agent), `createdAt` | 主键 `(sessionId, mode)`；`sessionId` 为 OrbytideUI 会话 id |
| `EmbeddingProfile` | `provider`, `model`, `baseUrl`, `keyRef`（引用名，不是密钥）, `dimensions`, `batchSize` | `(provider, model, dimensions, baseUrl)` 决定向量空间；换任一都必须重建索引 |
| `EmbeddingFingerprintEntry` | `slug`, `fingerprint`, `provider`, `model`, `chunkSize`, `chunkOverlap`, `vectorCount`, `updatedAt` | 主键 `slug`；只用于判断是否重建 |
| `ServiceHealth` | `component`(server/collector), `state`, `port`, `pid`, `lastCheckAt`, `message` | `component` 单例 |

命名规则：C# `record` 用 PascalCase；IPC 事件 `knowledge.*`；持久化 JSON 用 camelCase；上游字段名原样保留在 DTO 映射层，不污染领域模型。

---

## 6. 阶段依赖检查表（02-24）

标记：S = 必须串行；P = 可并行；G = 门禁（不通过不得进入下一阶段）。

| 阶段 | 依赖 | 类型 | 门禁 |
|---|---|---|---|
| 02 内置源码与可复现构建 | 01 | S | 离线 `npm ci --omit=dev` 成功、哈希锁定 |
| 03 双进程托管与自动初始化 | 02 | S | ✅ server+collector 同时 ready，绑定 127.0.0.1，kill 后无残留（`2b6cefd` → 本阶段） |
| 04 类型化客户端与 IPC | 03 | S | 契约生成一致、无页面直连 |
| 05 原生知识空间 | 04 | S | ✅ 工作区 CRUD 全走 UI，无浏览器；伪造的「空间固定」已移除 |
| 06 文档库与采集任务 | 05 | S | ✅ 上传 200 但 success=false 被正确识别；重复导入不静默翻倍；预览不穿越路径（`KnowledgeE2E` 81 项） |
| 07 嵌入与向量索引 | 06 | S | ✅ 提供方/密钥/诊断 + 重建执行与指纹回写；清缓存→删→嵌→复查→记录，真实引擎证明向量数被删后能补回（`EmbeddingProbe` 64 项、`KnowledgeE2E` 94 项含 [18] 13 项） |
| 08 统一 RAG 对话与引用 | 07 + ChatPipeline | S | ✅ 三档开关在输入框、检索失败不打断回合、`Query` 无来源必拒答、引用按轮次落盘且重试先清后写（`WebProbe` 205 / `KnowledgeProbe` 134）；真实模型引 `[n]` 未验证 |
| 09 模型/密钥/工作区设置统一 | 04 | P（与 05-08） | 只有一套 provider 配置 |
| 10 会话线程与历史 | 08 | S | 两套会话不出现 |
| 11 Agent 技能与 MCP | 08 | P（需 04） | 副作用经 ToolPermission |
| 12 Flows/记忆/命令/自动化 | 11 | S | 定时任务可停用且默认关闭 |
| 13 原创 Agent 提示词 | 11 | P | 不复制 leaked-prompts 原文 |
| 14 代码 Agent 工具与上下文 | 08, 13 | S | 与现有工具名兼容 |
| 15 原生 UI 设计系统 | 05-12 | P（持续） | 可访问性基线 |
| 16 数据迁移与备份 | 05-10 | S | 迁移后计数一致 |
| 17 安全隐私 | 03, 09 | P | 无出站遥测、密钥不进页面 |
| 18 性能与可靠性 | 08 | P | 冷启动/首字延迟有实测 |
| 19 自动化测试与 E2E | 全阶段 | P（持续） | 每阶段补契约测试 |
| 20 离线安装与升级 | 02, 03 | S | 干净机无 Node 也能跑 |
| 21 CI 与供应链 | 02 | P | 依赖锁定与 SBOM |
| 22 文档与开源增长 | 全阶段 | P | 文档与实现一致 |
| 23 上游同步 | 02 | P（周期性） | 补丁漂移检测通过 |
| 24 最终验收与 RC | 全部 | S | 矩阵每行有结论 |

可并行簇：{09, 11, 13, 17, 19, 22} 可在 05-08 落地期间启动；其余串行。


### ADR-0016 轨迹是磁盘上的证据层（09）

**背景**：出问题时，界面上只有"问了什么、答了什么"。系统提示词、检索进来的片段、工具的真实输出，都只在进程内存里；重启即消失。DeepSeek Harness 的轨迹页之所以有用，是因为它读的是 append-only 的会话日志。

**决定**：每一轮结束（完成、取消、失败都算）把这一轮写进 `sessions/<folder>/trace.json`：步骤化的 `system|user|context|assistant|tool`，带 `round`、`final`、`ms`、`ok`、token 数与时长。页面只渲染这份文件；实时事件只用于"本轮还在跑"的临时展示，`trajectory.state` 一到就清掉。

**代价与边界**：一份 trace 会被截断（系统 8k / 上下文与参数 4k / 工具输出 4k / 助手 20k），单份对话最多 60 轮。它回答"模型当时看见了什么"，不承担"完整存档"的职责——那是 `chat.json` 的事。

### ADR-0017 聊天先上线，工作区后准备；关闭有预算

**背景**：两个 WebView2 共用一个环境。旧的启动顺序是"助理核心 → 工作区核心 → 导航聊天页"，工作区一旦慢或卡住，聊天页永远不出现；关闭时同样的等待让进程多活十几秒，用户看到的是"关窗口不管用"。

**决定**：
1. 助理核心就绪后**立即**导航聊天页；工作区在后台 `WarmIdeHostAsync`，失败只发 `ide.state` 并记日志，20 秒未起就隐藏它的面板。
2. `OnClosing` 主动收尾（取消生成、停工作区、停引擎、释放 WebView2），两秒半预算到了直接 `Environment.Exit(0)`。

**为什么不反过来**：聊天是主界面，工作区是可选能力。让主界面等一个可选能力，是把可选能力的故障变成主界面的故障。

### ADR-0018 进度不弹卡；停止在输入框；开发者模式是唯一的证据闸门

**背景**：右下角那张"正在接收回答"浮动卡同时做三件事：报告进度、显示速率、提供取消。它挡住正文，数字对普通用户没有意义，而"取消"是唯一真正有用的东西。更根本的问题是：开发者模式虽然写在设置里，却只控制了两个 span——开关打开前后，会话下方的账单摘要、状态栏数字、代理与诊断区一模一样，等于没做。

**决定**：
1. 删掉浮动卡。接收进度只留在状态栏（开发者模式下才有速率/首字延迟）；"停止"迁到输入框右下角那颗按钮（生成中变成方形停止键），`Esc` 同义。
2. 开发者模式是**唯一**的证据闸门：速率、token、模型地址与接口、检索相关度、注入字符数、会话下方账单摘要、代理页、数据位置、运行诊断，全部由它控制。`性能与用量` 只是它的子选项，关掉总闸时一律不显示。
3. 排队发送必须有可见落点：输入框上方一行（文字 + 立即发送 / 编辑 / 取消），不再只靠一个两秒的 toast。

**代价**：停止键与发送键共用一个位置，误触即取消；用"方形 + 停止生成"的图标和 title 明确区分。状态栏在非开发者模式下几乎没有数字，排查问题必须先开开关——这正是"证据不是界面"的代价，也是它的目的。

### ADR-0019 dsh 只做可选的 Agent 引擎，不做聊天引擎

**背景**：DeepSeek Harness（dsh）的 headless profile 能一行命令跑完一个 agent 任务，`--json` 给出机器可读的事件流，`--session-id` 能续会话——这正是"把上游那套 agent loop 与工具生态搬过来"想要的入口。但实测（`DSH_ENGINE.md`）：

- `--json` 的 `text`/`thinking` 来自**已提交**的 `assistant/message`，整块到达，没有逐 token 流；
- 一次运行要起一个 Node 进程，冷启动 7.8–21 s；
- npm 装完 `node_modules` 是 1.4 GB，且要求 Node ≥ 24.9（发布包里的是 22）。

**决定**：

1. dsh 接在 **Agent / 搜索** 模式下，作为可选引擎；普通对话永远走原生流式路径。
2. 只有运行时真的存在时才允许切换；切换前探测，探测不到就拒绝并把"缺什么、放哪里"写进设置页。
3. 引擎选择落 `features.chatEngine`（`native` 默认），与界面偏好、模型配置分开存。
4. 会话号按对话目录落盘（`dsh-session.txt`），跟 `chat.json` 一起被移动、删除、回收。
5. 取消 = 杀整棵进程树；同一时刻只允许一个 dsh 运行，第二次直接拒绝并说明。

**代价**：dsh 模式下回答整段出现、工具确认不弹本应用的窗、图片附件进不去。这三条都写在设置页里，而不是等着用户自己发现。把 dsh 设成默认会掩盖这些代价，所以默认值不动。

**为什么不"源码级 fork"到底**：fork 的价值是能改、能重放、能跟上 n-1。目前补丁数是 0——桥全部在宿主侧，上游一行没动。在 Windows 上把 424 个包 `pnpm install && build` 跑通是另一笔工，且它换不来上面任何一条产品能力；真要走，路径写在 `DSH_ENGINE.md` 第六节。

### ADR-0020 聊天与轨迹共用一条事件日志；白盒复用是逐语义移植，不是文本粘贴

**背景**：用户要求把 DeepSeek Harness 的"轨迹记录 + 事件流 + 聊天底层"抠出来用。上游是 TypeScript，
本应用是 C#/WPF——把 `.ts` 贴进 `.cs` 不存在。而在此之前，聊天气泡来自 `chat.json` 的手写轮次表，
轨迹另存 `trace.json`：两份记录各自演化，压缩改了一份忘了另一份，就是"统计有轮次、正文却空"那类错。

**决定**：

1. 落盘换成上游的会话日志模型：`sessions/<folder>/session.v4.jsonl`，头行 + 事件信封 + `seq` 连号 +
   `surfaceOp` + `ignorable`。清单与规则见 `SESSION_LOG.md`。
2. 计时流照搬 `assistant-stream.ts`：每一条增量带真实时间压进 `assistant/message.stream`，
   TTFT 与节奏从这份记录算，不靠界面上计时器估算。
3. **轨迹与聊天都从这条日志推导**：`TrajectoryDocument` 与 `ChatEntry[]` 都是视图，
   `chat.transcript` 推送的是 `SessionChat.Transcript(log)`。没有第二份聊天记录。
4. 消息历史用 `surface` 推导（`append`/`replace` + `sourceEventSeqs`），为将来的压缩替换留好位置：
   被摘要吸收的消息从推导结果里消失，但事件仍在磁盘上，可审计。

**代价**：

- 一轮一个批次 append（不是逐事件），生成中被杀的这一轮不进日志。
- 只读 v4，没带代际迁移链；读到 v2/v3 的会话会明确拒绝而不是尽力读。
- 请求装配仍用 `chat.json` 的 `turns`（图片/附件/引用都在那一份里）。`deriveMessages()` 已经能
  产出等价的消息序列，但把装配整体切过去是下一步，不是这一步。

**为什么不"源码级 fork"**：桥在宿主侧，上游补丁 0 文件 0 行；把 424 个包 vendor 进仓库换不来
任何一条产品能力，只换来每两周跟一次上游的工。
