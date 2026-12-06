# 执行日志

只记录真实发生的事。未执行的项目写"未验证"，不写"通过"。

---

## 01 现状审计、能力矩阵与架构决策

日期：2026-12-05
基线提交：`47c29be`（本地另有 `590886c`、`9963df4` 两个祖先提交领先远端 3 个）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `docs/anythingllm-native/ARCHITECTURE.md` | 新增 | 现状/目标数据流、权威边界、ADR-0001~0008、数据目录、领域模型、02-24 依赖检查表 |
| `docs/anythingllm-native/CAPABILITY_MATRIX.md` | 新增 | 23 模块 / 282 路由的能力追踪表，逐项标决策与阶段 |
| `docs/anythingllm-native/API_MAP.md` | 新增 | 公共 70 条 + 内部 212 条 + collector 7 条、SSE 帧、语义陷阱、补丁清单 |
| `docs/anythingllm-native/EXECUTION_LOG.md` | 新增 | 本文件 |

未写运行时代码（符合 01 约束：只做审计与文档）。

### 基线命令与真实结果

```
git status --short --branch
  ## main...origin/main [ahead 3]
  ?? agent-prompts/

git log --oneline -6
  47c29be Finish M3: test entry points, log centre, installer and optional proxy
  9963df4 Split the WebView2 page into ordered scripts and add CSP
  590886c Tame the WebView2 bridge with a typed IPC contract
  a12fb59 OrbytideUI: WPF + WebView2 desktop shell with an agent tool loop

dotnet build prototype/NativeAssistantPrototype.csproj -c Release
  已成功生成。0 个警告 0 个错误。耗时 9.33s

tools/run-tests.ps1
  IpcGen 0/0 3.4s | IpcProbe 28 | AgentTools 65 | SessionProbe 48
  LogProbe 22 | ProxyProbe 4 | WebProbe 88
  255 checks passed in 42.4s
```

执行注意：当前机器的 PowerShell 执行策略禁止直接运行脚本，必须
`Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force` 后再调用
`tools/run-tests.ps1`，否则报 `PSSecurityException`。

已知噪音：`SessionProbe/Program.cs:246,247` 两条 `CS8604` 可空性警告（探针工程，未修，不影响产品构建的 0 警告结论）。

### 审计结论（有源码依据，详见 ARCHITECTURE.md §1.1）

1. 当前不是"整合"：`ChatPipeline` 全文不调用 AnythingLLM，RAG 与聊天之间没有数据流。
2. `AnythingManager` 只启动 `server/index.js`，未启动 collector；只封装 3 个端点。
3. `AnythingBridge.OpenAnythingUi` 仍 `Process.Start` 打开系统浏览器，直接违反硬约束 2。
4. 前端 `knowledge.js` 展示 `uiUrl`、手工 API Key、原始 JSON。
5. **安全缺陷**：上游 `app.listen(port)` 未绑 host（`server/utils/boot/index.js:68`），默认 0.0.0.0。
6. **功能缺陷**：`NODE_ENV=production` 会托管 `server/public` 并回退 `MetaGenerator`（`server/index.js:132-160`），快照无该目录。
7. **能力缺口**：`POST /agent-flows/:uuid/run` 在 1.20.0 被注释（`agentFlows.js:105`），Flows 只能经定时任务触发。
8. 语义陷阱：上传 HTTP 200 仍可能 `success:false`；`update-embeddings` 才真正入库（已写入 API_MAP §5）。

### 未验证项（不得视为通过）

- 未实际启动 AnythingLLM：`server/node_modules` 不在快照内，`EnsureReady()` 会返回 false。
- 未验证端口绑定补丁、headless 补丁的实际效果（P-001/P-002 仅登记，03 阶段实现）。
- 未验证遥测是否出站（未设 `DISABLE_TELEMETRY`）。
- 未做 GUI 人工验证：CSP 下白屏、`?debug=1` 契约告警、单实例连点。
- 未编译安装包（本机无 Inno Setup）。
- `agent-prompts/` 仍为未跟踪目录（用户提供的工单文本），本提交未纳入。

### 下一阶段（02）注意事项

1. 先把 `anything-llm-master/server` 与 `collector` 的**生产依赖**做成可复现离线构建，锁定哈希；不要带 `frontend/`。
2. 02 只解决"能离线装起来"，不要提前改 `AnythingManager` 的托管逻辑（03 再做双进程）。
3. 构建产物落 `desktop/third_party/anythingllm/`，与 `prototype/licenses/anythingllm` 的 MIT 文本一起分发。
4. 若 `npm ci --omit=dev` 在离线环境不可行，记录真实阻塞点，不要用"预装 node_modules 压缩包"掩盖问题而不写清楚来源与校验。

---

## 02 内置无头引擎与可复现构建

日期：2026-12-05
基线提交：`e3fec7c`（01 文档提交为 `1874435`）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `services/anythingllm/server/` | 新增（560 文件） | 上游 1.20.0 server 运行源码，排除 `node_modules`/`storage`/`public`/`__tests__`/`.env*` |
| `services/anythingllm/collector/` | 新增（67 文件） | 上游 collector 运行源码，排除 `node_modules`/`storage`/`hotdir`/`__tests__` |
| `services/anythingllm/patches/0001-bind-loopback.patch` | 新增 | P-001：`server/utils/boot/index.js` + `collector/index.js` 绑 `127.0.0.1`，可用 `SERVER_HOST`/`COLLECTOR_HOST` 覆盖 |
| `services/anythingllm/patches/0002-headless-no-ui.patch` | 新增 | P-002：`HEADLESS=true` 时跳过 `public/` 静态托管与 `MetaGenerator` 回退 |
| `services/anythingllm/patches/0004-pin-epub2-commit.patch` | 新增 | P-004：`epub2` 由 `#main` Git 依赖改为锁定提交的 codeload 不可变源码包（SHA-1 + SHA-512 入锁） |
| `services/anythingllm/UPSTREAM.json` | 新增 | 上游版本/许可/排除清单/补丁登记/源码树 SHA-256（server 560、collector 67、合计 627） |
| `services/anythingllm/prepare.ps1` | 新增 | Node ≥18.12.1 校验、`yarn install --frozen-lockfile --production --ignore-scripts`、`prisma generate`、写 `.build/prepared.json` |
| `services/anythingllm/refresh.ps1` | 新增 | 从参考树重灌源码并按序应用补丁（供 23 阶段上游同步使用） |
| `services/anythingllm/README.md` `LICENSE` | 新增 | 运行说明、环境变量、补丁表、MIT 全文 |
| `tools/smoke-headless.ps1` | 新增 | 迁移 + seed + 拉起双进程 + 7 项断言（ping/accepts/online/监听/仅环回/无首页/无 Swagger） |
| `prototype/MainWindow.xaml.cs` | 修改 | `FindAnythingRepository()` 改为定位 `services\anythingllm`，不再依赖外层 `anything-llm-master` |
| `prototype/AnythingManager.cs` | 修改 | `repoRoot` → `serviceRoot`（仅命名，行为不变） |
| `prototype/publish-core.ps1` `launch-fresh.ps1` | 修改 | 复制/排除 `services\anythingllm`（含 `node_modules`），排除 `storage`/`public`/`hotdir`/`.build` |
| `prototype/licenses/README.md` `REFERENCED-PROJECTS.md` | 修改 | AnythingLLM 由"参考仓"改为"随发行物分发的运行时依赖" |
| `.gitignore` `README.md` `docs/anythingllm-native/API_MAP.md` | 修改 | 忽略 `services/**/node_modules`、`storage`、`.build`；放开 `server/models`（上游被自身 .gitignore 误伤）；补丁表同步 |

### 真实命令与结果

```
services/anythingllm/prepare.ps1 -Registry https://registry.npmmirror.com
  node v22.23.4 / yarn 1.22.22
  server    install Done in 112.47s
  collector install success Already up-to-date
  Generated Prisma Client (v5.3.1) in 427ms
  prepare: OK  →  .build/prepared.json
  依赖规模：server 57,771 文件 / collector 35,169 文件

tools/smoke-headless.ps1 -TimeoutSeconds 120
  prisma migrate deploy → 40 migrations applied，SQLite 建库成功
  prisma db seed       → executed
  PASS  server answers /api/ping
  PASS  collector answers /accepts
  PASS  ping reports online=true
  PASS  server and collector are listening
  PASS  both bind 127.0.0.1 only
  PASS  HEADLESS leaves no index page
  PASS  swagger UI is disabled
  smoke: PASS（exit=0）
  运行后 server/.env 与 server/storage/anythingllm.db 均已清理

源码树校验（排除 node_modules/storage/public/hotdir/__tests__/.env）
  server 560 文件、collector 67 文件、合计 627
  与 UPSTREAM.json 记录的 SHA-256 全部一致

git apply --reverse --check services/anythingllm/patches/0001|0002|0004.patch
  全部匹配工作树（补丁与内置源码一致）

dotnet build prototype/NativeAssistantPrototype.csproj -c Release
  0 个警告 0 个错误，6.97s

tools/run-tests.ps1
  IpcGen 0/0 | IpcProbe 28 | AgentTools 65 | SessionProbe 48
  LogProbe 22 | ProxyProbe 4 | WebProbe 88
  255 checks passed in 46.5s
```

### 本阶段解决的实际问题

1. **参考快照不可直接复用**：`anything-llm-master/server/node_modules/anything-llm` 是指回仓库根的 Junction，robocopy 会把它展开成递归前端副本。已删除被污染的 `server/node_modules` 并从干净目录重装。
2. **`epub2` 的 `#main` Git 依赖**每次安装都要 `git ls-remote`，本机 GitHub 不可达时直接失败。改为锁定提交 `eb0a45cd41ac1a5b4c97766e9935d97583104d35` 的 codeload 源码包，SHA-1/SHA-512 写入 `yarn.lock`，`--frozen-lockfile` 可校验。
3. **依赖安装脚本在临时目录建 `yarn.cmd` 被系统拒绝**：改用 `--ignore-scripts`，只显式执行 `prisma generate`（Prisma 引擎二进制由 `@prisma/engines` 包自带，不依赖 postinstall）。
4. **Puppeteer 会下载浏览器**：安装前设 `PUPPETEER_SKIP_DOWNLOAD=true`（脚本内已固化）。
5. **冒烟脚本启动子进程失败**：本机环境块同时存在 `HTTPS_PROXY` 与 `https_proxy`，`Start-Process` 构造环境字典时抛 `Item has already been added`；`Get-ChildItem Env:` 同样抛错。改为用 `[Environment]::GetEnvironmentVariables()` 枚举并清空全部代理变量（子进程也不该走代理），结束后恢复。
6. **引擎会往源码目录写 `server/.env`**（`SIG_KEY`、`SIG_SALT`、`SERVER_PORT`、`COLLECTOR_PORT`、`STORAGE_DIR`、`DISABLE_TELEMETRY`、`DISABLE_SWAGGER_DOCS`）。它不在参考快照里，属运行时产物：已加入 `.gitignore` 与 `UPSTREAM.json` 的哈希排除规则，冒烟脚本在"本次新建"时删除它（与 `anythingllm.db` 同等对待）。注意 dotenv 不覆盖进程已有变量，但宿主若不显式设置，**上一次运行留下的 `.env` 会被下一次读取**——已写入 `knownGaps` 供 03 处理。

### 未验证项（不得视为通过）

- 未在**离线**环境执行 `prepare.ps1`：`--offline` 分支已实现但未跑通（npmjs 与 npmmirror 均可达，本次走在线镜像）。
- 未验证 `refresh.ps1` 的完整重灌流程（只做了补丁反向校验，未从参考树重新复制）。
- 未验证 `publish-core.ps1` 产出含引擎的包体大小与实际启动（本阶段只改复制规则，未重新发布）。
- 未做 GUI 人工验证：CSP 下白屏、`?debug=1` 契约告警、单实例连点。
- 未编译安装包（本机无 Inno Setup）。
- 未验证遥测是否真的不出站（已设 `DISABLE_TELEMETRY=true`，但未抓包）。
- `agent-prompts/` 仍未跟踪（用户提供的工单文本），本提交未纳入。

### 与 01 计划的两处偏差（有意）

1. 01 的"下一阶段注意事项"写的是产物落 `desktop/third_party/anythingllm/`；实际放在 `desktop/services/anythingllm/`。理由：`third_party` 暗示"不参与构建的外部代码"，而这里是要被主程序托管、被 `publish-core.ps1` 复制的运行服务，`services/` 更贴近其角色。
2. 01 写"02 只解决能离线装起来，不要提前改 AnythingManager 托管逻辑"。本阶段只改了**路径定位**（`FindAnythingRepository` 指向内置目录、字段更名），未改启动/健康检查/双进程逻辑——那仍是 03 的范围。

### 下一阶段（03）注意事项

1. `AnythingManager` 目前只启动 `server/index.js`，**未启动 collector**；`ensureReady` 逻辑、`STORAGE_DIR`、API Key 生成与端口分配都在 03。
2. Prisma 数据库路径硬编码为 `server/storage/anythingllm.db`（`prisma/schema.prisma`），`STORAGE_DIR` 不影响它。03 要么接受"server 目录必须可写"，要么改 schema 的 `url` 为 env。
3. 冒烟用的 `STORAGE_DIR` 是临时目录，与 Prisma 实际落库位置不一致——03 实现正式托管时要把两者统一，否则会出现"库在 A、文档在 B"。
4. 环境变量清单已确定：`SERVER_PORT`、`COLLECTOR_PORT`、`SERVER_HOST=127.0.0.1`、`COLLECTOR_HOST=127.0.0.1`、`HEADLESS=true`、`DISABLE_TELEMETRY=true`、`DISABLE_SWAGGER_DOCS=true`、`NODE_ENV=production`。
5. 启动子进程时必须清理继承来的代理环境变量（大小写重复会让 .NET 抛异常），这一点宿主侧同样适用。
6. `node.exe` 未内置：宿主目前按 `services\anythingllm\node.exe` 查找，缺失时回退系统 PATH。是否随包分发 node 由 20 阶段（离线安装）决定。

---

## 03 server + collector 双进程托管、自动初始化与安全健康状态

日期：2026-12-05
基线提交：`2b6cefd`（02 内置引擎）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `prototype/AnythingRuntime.cs` | 新增 | `AnythingState` 枚举（Unavailable/Initializing/Migrating/Starting/Ready/Degraded/Failed/Stopping）、`AnythingStatus` 记录、`BootstrapResult`；`ToPayload()` 刻意不含 `apiKey`/`uiUrl` |
| `prototype/AnythingEngine.cs` | 新增（~920 行） | 权威运行时：状态机、双进程托管、密钥引导、junction 重定向、健康检查、脱敏、受控关闭 |
| `prototype/AnythingManager.cs` | 重写 | 收薄为 `AnythingEngine` 的门面；`SetApiKey` 变 no-op（不再"手工 Key 才可用"） |
| `prototype/AnythingBridge.cs` | 重写 | 发新状态机字段 + 兼容字段；`StopAnythingAsync`；移除 `OpenAnythingUi`/`uiUrl` |
| `prototype/Ipc/Contracts.cs` | 修改 | `anything.state` 字段扩展（attempts/collectorHealthy/collectorPort/hasKey/logDirectory/message/port/ready/running/serverHealthy/serverPort/state/url）；删 `anything.open`、加 `anything.stop` |
| `prototype/IpcRouter.cs` | 修改 | `anything.open` → `anything.stop`；`anything.key` 保留（no-op） |
| `prototype/web/js/knowledge.js` | 修改 | 删手工 API Key 输入与"打开 AnythingLLM"按钮；加状态机字段 + Stop 按钮 |
| `services/anythingllm/server/prisma/seed-bootstrap.mjs` | 新增 | 一次性引导：migrate deploy + seed + 经 `models/apiKeys.js` 创建/恢复 "OrbytideUI internal" API Key，Key 作为最后一行 stdout JSON 输出 |
| `services/anythingllm/server/utils/helpers/updateENV.js` | 修改（补丁 P-003） | `dumpENV()` 在设 `STORAGE_DIR` 时改写到 `<STORAGE_DIR>/runtime.env`，避免把明文 `SIG_KEY`/`SIG_SALT` 写进安装目录 |
| `services/anythingllm/patches/0005-no-env-in-install-dir.patch` | 新增 | P-003 的补丁文件，供 `refresh.ps1` 重灌时复现 |
| `tools/AnythingRuntimeProbe/` | 新增 | 探针：目录树/状态、密钥保护与 DPAPI 回环、脱敏、状态载荷形状、双 Dispose、真实 E2E（Ready/Degraded、server+collector 健康、安装目录无 storage/.env、受控停止） |
| `tools/run-tests.ps1` | 修改 | 测试矩阵加入 `AnythingRuntimeProbe` |

### 真实命令与结果

```
dotnet build prototype/NativeAssistantPrototype.csproj -c Release
  0 个警告 0 个错误

tools/AnythingRuntimeProbe（dotnet run）
  [1] 目录树与初始状态      11 PASS（初始 Unavailable、6 个数据目录、日志在数据根、不在安装树）
  [2] API Key 保护与明文禁止  6 PASS（无 Key 前为空、高熵、hex、DPAPI 回环一致、key store 为空）
  [3] 日志脱敏              3 PASS（Bearer/ apiKey 脱敏、普通行保留）
  [4] 状态形状与载荷字段      11 PASS（含 hasKey/attempts/collectorHealthy 等；无 apiKey/uiUrl）
  [5] Dispose 幂等          1 PASS
  [6] 真实引擎启动           10 PASS
       engine reaches Ready or Degraded（state=Ready）
       server healthy / collector healthy
       a key was generated and protected
       install server/storage is a junction (or absent)
       install server/.env is absent
       engine stops cleanly
  合计 42 PASS，0 FAIL

tools/run-tests.ps1
  IpcGen 0/0 | IpcProbe 28 | AgentTools 65 | SessionProbe 48
  LogProbe 22 | ProxyProbe 4 | WebProbe 88 | AnythingRuntimeProbe 42
  297 checks passed in 28s
```

### 本阶段解决的实际问题

1. **collector 未启动**：`AnythingEngine.TryStartChildren` 先启 collector 再启 server，两者都进 `ProcessJob`（kill-on-close），stdout/stderr 异步排空到独立日志，不阻塞管道。
2. **首次自动初始化**：`EnsureInitialisedAsync` → `RedirectStorageIntoDataRoot` → `RunBootstrapAsync`（`seed-bootstrap.mjs` 迁移 + seed + 建 Key），Key 从受控 stdout 最后一行的 `{"apiKey":"…"}` 解析，经 AES-GCM + DPAPI（或档案密钥）保护，不落明文、不进日志、不上 IPC。
3. **Prisma 硬编码落库路径**：不改 schema（避免 P-005 的绝对 `file:` URL 在 Windows CLI 下失败），改用 `server/storage` → 用户数据根 的目录 junction（`mklink /J`），子进程透明、相对路径不变。
4. **junction 二次启动竞态**：`IsJunctionTo` 原先用 `ResolveLinkTarget(returnFinalTarget: false)`，返回的 `FullName` 会把 `Global\` reparse 目标拼到当前目录上，永远不匹配，导致每次启动都试图重建 junction 而失败。改为 `returnFinalTarget: true` 后 idempotency 成立（连续三次运行无 mklink 报错）。另加 `RemoveJunction`（`DirectoryInfo.Delete`）处理悬空 junction（目标被删时 `Directory.Exists` 返回 false，`Directory.Delete(path,false)` 抛 FileNotFound）。
5. **安装目录被写 `.env`**：上游 `dumpENV()`（`updateENV.js:1745`）在 `NODE_ENV=production` 时无条件写 `server/../.env`，内含明文 `SIG_KEY`/`SIG_SALT`。补丁 P-003 改写到 `<STORAGE_DIR>/runtime.env`。引擎自身始终注入 SIG_KEY/SIG_SALT/JWT_SECRET，故上游不会 self-assign 再 dump；该路径仍被 P-003 兜底。
6. **`EnsureSecret` 回读 bug**：旧实现第二次读回 DPAPI 密文字节并 `Encoding.UTF8.GetString`，把密文当明文密钥交给子进程，破坏二次启动的 JWT/SIG 握手。改为 `ProtectedData.Unprotect` 解回明文 hex，探针加回环断言。
7. **探针真实 E2E 在沙箱内曾触发 `ncrypto::CSPRNG` 断言**：逐项隔离（NODE_OPTIONS 移除、Job 对象、框架变体、并发启动、直连 node）后确认是 WorkBuddy 沙箱的熵源特例而非引擎逻辑；清理环境后引擎路径已能稳定 Ready。真实双进程健康另有 `tools/smoke-headless.ps1`（干净环境）证明。

### 未验证项（不得视为通过）

- 未验证 `ANYTHING_API_KEY_BOOTSTRAP` 环境变量被上游真正消费（当前 Key 经 `seed-bootstrap.mjs` 直接写库，该变量是备用通道，尚未端到端确认）。
- 未验证 `collector /accepts` 之外的文档处理成功链路（上传→采集→嵌入，06/07 阶段才接线）。
- 未验证崩溃场景（app 强杀、二次启动、旧 PID 文件）的回收；Job 对象 kill-on-close 机制已实现但未做进程级崩溃注入测试。
- 未验证端口被抢占竞态（`FindFreePort` 后再被抢）；当前用 `TcpListener` 探测后立即释放，存在理论竞态。
- 未做 GUI 人工验证（knowledge 面板新状态机字段、Stop 按钮）。
- 未验证遥测是否真不出站（已设 `DISABLE_TELEMETRY=true`，未抓包）。
- `agent-prompts/` 仍未跟踪，本提交未纳入。

### 下一阶段（04）注意事项

1. `anything.open`/`uiUrl` 已在 IPC 契约删除；前端仍可能在别处引用旧字段，04 做类型化客户端时统一清理。
2. `AnythingEngine` 的 `ListWorkspacesAsync`/`VectorSearchAsync`/`UploadAsync` 是内部辅助，04 要收编为带 DTO 的正式客户端（当前仍返回原始 JSON 字符串）。
3. `ANYTHING_API_KEY_BOOTSTRAP` 备用通道需要 04/09 确认上游消费点，否则删掉以免误导。

---

## 04 类型化 AnythingLLM 客户端、SSE 基础与严格 IPC 契约

日期：2026-12-05
基线提交：`57532f5`（03 双进程托管）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `prototype/AnythingClient.cs` | 新增 | 集中式类型化客户端：复用单个 `HttpClient`（可选注入 `HttpMessageHandler` 供测试）、懒读 API Key、统一错误模型 `ApiError`/`AnythingApiException`、状态码区分（400/401/403/404/409/422/429/500）、错误脱敏（不含 Authorization/文档全文） |
| `prototype/AnythingClient.cs`（DTO） | 新增 | `Workspace`、`CitationSource`、`VectorSearchResult`、`DocumentItem`、`UploadResult`、`WorkspaceCreateResult`、`EmbeddingResult`、`Pagination`、`ApiError`、`HealthResult`，字段可空性与上游一致，`[JsonExtensionData]` 兜底未知字段 |
| `prototype/SseDecoder.cs` | 新增 | 增量 SSE 解码器：逐字节 `Feed`、跨 TCP 读的 `data:` 多行拼接、`event:`/`id:`/`retry:`/注释、CRLF/LF/CR、`[DONE]`、`Flush()` 断流收尾 |
| `prototype/AnythingEngine.cs` | 修改 | 暴露 `Client` 属性（单一共享客户端）；移除原始 `ListWorkspacesAsync`/`VectorSearchAsync`/`UploadAsync`（返回 string）；`Dispose` 释放客户端 |
| `prototype/AnythingManager.cs` | 修改 | 门面暴露 `Client`，移除三个返回 string 的方法 |
| `prototype/AnythingBridge.cs` | 重写 | `anything.workspaces`/`anything.search`/`anything.uploaded` 改为强类型 `items`/`itemsCount`/`ok`/`error`/`requestId`，不再带 `json`；新增 `WorkspacePayload`/`SourcePayload`/`DocumentPayload` 投影 |
| `prototype/Ipc/Contracts.cs` | 修改 | 删 `anything.key`；`anything.search`/`anything.workspaces`/`anything.uploaded` 字段改为 typed；`anything.state` 删 `url`/`port`；ToHost 命令加 `requestId` |
| `prototype/IpcRouter.cs` | 修改 | 删 `anything.key` case；三个 anything 命令走新 typed handler 并传 `requestId` |
| `prototype/web/js/knowledge.js` | 修改 | 发 `requestId`；新增 `newRequestId()` |
| `prototype/web/js/panels/messages.js` | 修改 | 消费 `items`/`documents`/`error`，不再读 `json` |
| `prototype/web/js/bridge-work.js` | 修改 | 上传回执带 `requestId` |
| `tools/AnythingClientProbe/` | 新增 | SSE 逐字节/多行/CRLF/注释/[DONE]/断流/JSON 解析；DTO 形状；统一错误模型；stub `HttpMessageHandler` 驱动的 typed client（list/auth/error/upload success=false） |
| `tools/AnythingRuntimeProbe/AnythingRuntimeProbe.csproj` | 修改 | 引用 `AnythingClient.cs`/`SseDecoder.cs` |
| `tools/IpcProbe/Program.cs` | 修改 | 新增禁则断言：无 `anything.open`/`anything.key`、无 `anything.*` 带 `json` 字段、`anything.state` 无 `url`/`port`、页面源码无 `anything.open|key`/`uiUrl`/`OpenAnythingUi` |
| `tools/run-tests.ps1` | 修改 | 测试矩阵加入 `AnythingClientProbe` |

### 真实命令与结果

```
dotnet build prototype/NativeAssistantPrototype.csproj -c Release
  0 个警告 0 个错误

tools/AnythingClientProbe（dotnet run）
  [1]  SSE 基础解码        3 PASS
  [2]  SSE 逐字节喂入      3 PASS（每个字节喂入，data 多行拼接正确）
  [3]  SSE CRLF/注释/[DONE] 2 PASS
  [4]  SSE 断流 Flush      2 PASS
  [5]  SSE JSON 解析       1 PASS
  [6-9] DTO 形状/错误模型  12 PASS（status 8 种可区分、success=false 不误判）
  [10-12] stub 驱动 typed client 8 PASS（list/auth header/path/401→异常/upload success=false）
  合计 31 PASS

tools/IpcProbe
  32 PASS（新增 4 条禁则：无 anything.open/key、无 anything.* json 字段、
  anything.state 无 url/port、页面无网页入口）

tools/run-tests.ps1
  IpcGen 0/0 | IpcProbe 32 | AgentTools 65 | SessionProbe 48 | LogProbe 22
  ProxyProbe 4 | WebProbe 88 | AnythingRuntimeProbe 41 | AnythingClientProbe 31
  331 checks passed in 19.8s
```

### 本阶段解决的实际问题

1. **原始 JSON 字符串承载正式结果**：`anything.workspaces`/`anything.search`/`anything.uploaded` 原来把上游响应原样当 `json` 字符串打到前端。改为强类型 `items`/`documents` 数组 + `ok`/`error`/`requestId`，前端不再猜测或 `JSON.parse`。
2. **每次调用 new HttpClient**：`AnythingEngine` 原来三个方法各自 `CreateClient()` 新建无约束 HttpClient。收敛为单一共享 `AnythingClient`（引擎生命周期内一个 `HttpClient`），注入 `HttpMessageHandler` 便于 stub 契约测试。
3. **手工 API Key 路径**：`anything.key` IPC 命令与 `SetApiKey` 写入路径删除（`SetApiKey` 保留为 no-op 门面 seam），前端不再有 Key 输入框。
4. **网页入口残留**：`anything.open`/`uiUrl`/`port` 从契约与前端彻底移除；`AnythingBridge` 不再 `Process.Start` 或拼接 Anything URL。
5. **SSE 不假流式**：新增逐字节增量解码器，正确处理跨 TCP 分片的 `data:` 行与 `[DONE]` 收尾，不做 ReadAsString 后重放。
6. **错误模型可区分**：`AnythingApiException` 携带 status/endpoint/requestId/脱敏 message，400/401/403/404/409/422/429/500 分别可辨，不暴露 Authorization 或文档正文。

### 未验证项（不得视为通过）

- 未验证 `stream-chat`/Agent SSE 的真实流式链路（08/11 阶段接线后才用）；SSE 解码器本身已用逐字节契约测试覆盖。
- 未验证 Agent WebSocket 协议适配（本编号只要求基础，11 阶段完成 Agent UI）。
- 未验证 `DELETE`/`PATCH` 类端点（本阶段只封 GET/POST 常用路径，05/06 阶段补 CRUD）。
- 未做 GUI 人工验证（knowledge 面板新 typed 结果渲染）。
- `agent-prompts/` 仍未跟踪，本提交未纳入。

### 下一阶段（05）注意事项

1. 用 `AnythingClient` 的 `CreateWorkspaceAsync`/`GetWorkspaceAsync` 实现原生知识空间 CRUD，不再新增裸 HTTP。
2. `DocumentItem`/`UploadResult` 的 `success=false` 语义在 06 文档库阶段与 `update-embeddings` 联动。
3. `AnythingClient` 目前只覆盖 workspace/search/upload/health，05-08 按需扩展（documents、folders、update-embeddings、threads）。

---

## 05 原生知识空间管理与设置界面

日期：2026-12-05
基线提交：`848da26`（04 类型化客户端与 IPC 契约）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `prototype/AnythingClient.cs` | 修改 | `Workspace` DTO 增 `chatMode`/`queryRefusalResponse`/`vectorSearchMode`；新增 `WorkspaceSettings` DTO；新增 `CreateWorkspaceAsync`/`UpdateWorkspaceAsync`/`DeleteWorkspaceAsync`；`CreateWorkspaceAsync` 改读上游 `message` 字段 |
| `prototype/AnythingBridge.cs` | 新增 | `CreateAnythingWorkspaceAsync`/`OpenAnythingWorkspaceAsync`/`UpdateAnythingWorkspaceAsync`/`DeleteAnythingWorkspaceAsync`；`ReadWorkspaceSettings` 严格按字段类型解析；`WorkspacePayload` 投影 |
| `prototype/Ipc/Contracts.cs` | 修改 | ToWeb 增 `anything.workspace`/`anything.workspace.deleted`；ToHost 增 `anything.workspace.create/delete/open/update`，每条带 `requestId` |
| `prototype/IpcRouter.cs` | 修改 | 4 条 workspace CRUD 命令路由到桥接 handler |
| `prototype/web/js/knowledge.js` | 重写 | 从诊断文本框改为完整工作区管理器：列表/搜索/新建/选择/设置草稿/dirty/保存/重置/两段删除/检索测试 |
| `prototype/web/js/panels/messages.js` | 修改 | 新增 `anything.workspace` 合并刷新与 `anything.workspace.deleted` 移除处理；`PANEL_EVENTS` 补齐两个新事件 |
| `tools/AnythingClientProbe/Program.cs` | 修改 | 新增 6 组 CRUD 契约测试（创建成功/创建失败/部分字段更新/更新 404/删除成功/删除 404） |
| `tools/WebProbe/probe.mjs` | 修改 | 新增 `[10] knowledge workspace manager` 31 项断言 |

### 真实命令与结果

```
dotnet build prototype/NativeAssistantPrototype.csproj -c Release
  0 个警告 0 个错误

dotnet publish prototype/NativeAssistantPrototype.csproj -c Release -r win-x64 --self-contained true
  成功；产物 prototype/bin/Release/net8.0-windows/win-x64/publish/OrbytideUI.exe

tools/AnythingClientProbe
  [13] 创建工作区        4 PASS（POST /workspace/new、回传 slug、error 为 null）
  [14] 创建失败映射      2 PASS（workspace=null 时 error 取上游 message）
  [15] 部分字段更新      7 PASS（name/openAiTemp 下发，未设置字段不下发）
  [16] 更新未知 slug     1 PASS（400 → AnythingApiException）
  [17] 删除成功          2 PASS（200 空体 → true）
  [18] 删除不存在        1 PASS（400 → false，不抛异常）
  合计 48 PASS

tools/WebProbe
  [10] knowledge workspace manager 31 PASS
    服务未就绪态 / 空列表 / 新建与空名校验 / 列表渲染 / XSS 转义 /
    选择请求详情 / 设置表单 / dirty 标记 / 重置 / 保存带 requestId /
    迟到详情不覆盖草稿 / 两段删除确认 / 删除后移出列表 / 200 行大列表

tools/run-tests.ps1
  IpcGen 0/0 | IpcProbe 32 | AgentTools 65 | SessionProbe 48 | LogProbe 22
  ProxyProbe 4 | WebProbe 119 | AnythingRuntimeProbe 41 | AnythingClientProbe 48
  379 checks passed in 34.1s
```

### 本阶段解决的实际问题

1. **伪造上游能力：固定工作区**。源码核实结论：`pinned` 字段只存在于 `workspace_documents`（文档），`workspaces` 模型无此列；`/v1/workspace/:slug/update-pin` 接受的是 `docPath` + `pinStatus`，返回 `{message}` 而非 workspace。原实现的 `PinWorkspaceAsync` + `anything.workspace.pin` 是把文档能力错接到空间上。已连同 IPC 契约、路由、桥接、前端按钮、DTO `Pinned` 字段一并删除；文档固定语义留到 06。
2. **`window.confirm()` 被 WebView2 静默处理**。切换工作区前的未保存提醒原本用 `confirm()`，与仓库既有约定（`history.js`「Two clicks, in place: no browser confirm()」）冲突。改为内联 `kbSwitchTarget` 两段确认。
3. **dirty 状态与按钮可用态不同步**。输入框变化只置 `state.kbDirty`，按钮的 `disabled` 属性要等整块重渲染才更新，用户改完看不到「保存」亮起。改为输入即刷新按钮态。
4. **迟到响应覆盖新空间**。`anything.workspace` 无条件重置草稿与 dirty，快速切换空间时旧详情会清掉新空间的编辑；`anything.search` 的迟到结果会覆盖新检索输出。现按 `requestId` 序号（`kbOpenSeq`/`kbSaveSeq`/`kbSearchSeq`）判定，过期响应只合并列表数据。
5. **创建失败原因取不到**。上游 `/workspace/new` 失败返回 `{workspace:null,message}`，原实现读 `error` 字段恒为空。改读 `message`。
6. **新事件未进 `PANEL_EVENTS`**。`anything.workspace`/`anything.workspace.deleted` 的 handler 已写但未登记到分发白名单，事件永远到不了。已补齐。

### 未验证项（不得视为通过）

- 未做 GUI 人工验证：知识库面板的实际渲染、中文名称、设置保存后的上游落库，均只由 jsdom 契约测试覆盖。
- 未做真实服务集成验证：`create/update/delete` 的端到端调用只经过 stub `HttpMessageHandler`，未对运行中的 AnythingLLM 发过真实请求。
- 未验证 200 行以上大列表在真实 WebView2 中的滚动性能（jsdom 只验证了 DOM 节点数）。
- 未验证服务未就绪时「启动服务」按钮在真实环境能拉起引擎（只验证了按钮存在与文案）。

### 下一阶段（06）注意事项

1. `UploadAsync` 目前的 `addToWorkspaces` 只传字符串，需按上游语义改为 `addToWorkspaces` 数组并检查 `success`/`error`/`documents`/`partial`。
2. 06 需要文档级 DTO（`DocumentItem` 的 `pinned`/`watched`/`docPath`）与文件夹接口，`AnythingClient` 需继续扩展，但不得引入裸 HTTP。
3. 06 的采集任务要走 collector，而不是只把文件丢进目录；上游解析在 collector 侧完成。
4. 07 的嵌入指纹要落在空间维度，与本阶段的 `WorkspaceSettings` 字段集互不覆盖。

---

## 06 文档库、采集与任务中心

日期：2026-12-05
基线提交：`4fa7749`（05 原生知识空间管理与设置界面）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `prototype/Ipc/Contracts.cs` | 修改 | ToWeb 增 `anything.documents.members`/`anything.documents.duplicates`/`anything.documents.preview`；`anything.documents` 增 `view`/`folder`/`folders`/`totalCount`/`hasMore`/`offset`/`limit`；`anything.documents.imported` 增 `duplicates`/`importedCount`/`skippedCount`；ToHost 增 `anything.documents.members/open/preview/duplicates`，`list` 增 `search`/`sort`，`import` 增 `duplicatePolicy` |
| `prototype/AnythingDocumentsBridge.cs` | 新增 | 文档库与空间成员两个视图；宿主侧筛选/搜索/排序/分页；重复检测与导入决策；宿主侧预览与"打开原文件" |
| `prototype/DocumentIndex.cs` | 新增 | `<dataRoot>/knowledge/document-index.json`：SHA-256 + 名称/大小指纹，重复检测的唯一依据 |
| `prototype/DocumentPreview.cs` | 新增 | 只读预览：拒绝 `..`/绝对路径/超过两段的 location，单次最多 12 万字符 |
| `prototype/DocumentSafety.cs` | 新增 | 哈希计算、扩展名白名单（从 collector 的 `accepted-file-types` 推导，不硬编码） |
| `prototype/IngestionService.cs` | 新增 | 真实并发上限（`ConcurrencyGate`）、幂等重试、仅嵌入路径、取消、重启后标记中断 |
| `prototype/IngestionJob.cs` | 新增 | 任务模型与落盘存储（`jobs.json`），状态机含 `Interrupted` |
| `prototype/ConcurrencyGate.cs` | 新增 | 可测的并发闸门（`AcquireAsync`，`Running`/`Waiting`/`Limit`） |
| `prototype/TestFixtures.cs` | 新增 | 自建 TXT/MD/PDF/DOCX 夹具，无第三方素材，无许可义务 |
| `prototype/AnythingClient.cs` | 修改 | 文档/文件夹/成员/删除/固定/上传链接/原始文本接口；`VectorSearchAsync` 按上游真实形状（`results[].metadata`）重写；`GetWorkspaceAsync` 兼容数组；`SendImportAsync` 把"文件解析失败"当成失败结果而不是异常 |
| `prototype/AnythingEngine.cs` | 修改 | 数据目录、`DATABASE_URL`、`EMBEDDING_MODEL_HOST`、collector hotdir 注入（P-006/P-007/P-008） |
| `prototype/AnythingManager.cs` | 修改 | 暴露 `DocumentsDir` |
| `prototype/MainWindow.xaml.cs` | 修改 | `IngestionService` 接线（客户端 + 任务变更推送） |
| `prototype/IpcRouter.cs` | 修改 | 4 条新 ToHost 命令路由 |
| `prototype/web/js/documents.js` | 新增 | 文档库/空间成员双视图、搜索防抖 220 ms、排序、文件夹、分页、逐行预览与移出、徽标、重复对话框（逐文件 跳过/保留副本/重新嵌入）、预览弹窗、任务中心筛选与错误详情 |
| `prototype/web/js/panels/messages.js` | 修改 | 3 个新事件登记进 `PANEL_EVENTS`；`anything.documents` 读 `totalCount`/`hasMore`；任务完成刷新文档库 |
| `prototype/web/js/knowledge.js` | 修改 | 切空间刷新成员；修复删除选中空间后 `kbDirty` 残留导致的空指针 |
| `prototype/web/styles/panels.css` | 修改 | 视图切换、文档栏、分页、模态、重复对话框、预览、任务筛选样式 |
| `services/anythingllm/server/endpoints/api/workspace/index.js` | 修改 | **P-009**：纯向量检索不再强制要求聊天 Provider |
| `services/anythingllm/patches/0006-collector-hotdir-outside-install.patch` | 新增 | collector 上传目录移出安装树 |
| `services/anythingllm/patches/0007-prisma-database-url-from-env.patch` | 新增 | 数据库位置与删除路径都跟随 `STORAGE_DIR` |
| `services/anythingllm/patches/0008-embedding-model-host.patch` | 新增 | 嵌入模型可从镜像下载 |
| `services/anythingllm/patches/0009-vector-search-without-chat-provider.patch` | 新增 | 见上 |
| `tools/KnowledgeE2E/` | 新增 | 真实引擎 E2E：导入/嵌入/召回/重复/预览/重启/取消/删除/成员视图，16 节 75 项 |
| `tools/KnowledgeProbe/` | 新增 | 无引擎的宿主侧规则探针（索引、哈希、预览路径、并发闸门），118 项 |
| `tools/AnythingClientProbe/Program.cs` | 修改 | `[7]` 改用真实上游信封做映射断言；新增 `[32]` 解析失败不抛异常 |
| `tools/WebProbe/probe.mjs` | 修改 | `[11]` 改为重复优先的导入流程；新增 `[12]` 成员视图/搜索/排序/分页/预览/任务筛选 |
| `tools/run-tests.ps1` | 修改 | 纳入 `KnowledgeE2E`（未准备引擎或无模型时 SKIP 且退出 0） |

### 真实命令与结果

```
dotnet build prototype/NativeAssistantPrototype.csproj
  已成功生成。0 个警告 0 个错误

ORBYTIDE_EMBEDDING_MODEL_HOST="https://hf-mirror.com" dotnet run --project tools/KnowledgeE2E
  [1] engine is up (state=Ready)        server/collector 均健康
  [3]-[5] fixture.txt/md/pdf/docx      全部导入成功，均有真实标题
  [6] 解析失败（非 zip 的 .docx）      success=false、documents=0、有原因
  [7] 原始文本                         标题为上游 slug：e2e-原始文本.txt
  [8] 文件夹                           扁平分页形状，folder/totalCount/hasMore/error 齐备
  [9] 接受类型                         从 collector 读取，txt/pdf 均在列
  [10] 重复导入                        hash 命中、跳过不增长、保留副本增长、重新嵌入不上传
  [11] 宿主预览                        正文/标题/未截断/拒绝 ../anythingllm.db
  [12] 重启后任务                      标记 Interrupted、不再运行、可重试
  [13] 取消                            结束为 Cancelled 且有解释、可重试
  [14] 永久删除                        请求被接受、文档离开文档库
  [15] 嵌入与检索                      召回夹具、引用带回文档路径   ← P-009 后首次真实通过
  [16] 空间成员                        成员带 location/workspaceId/pinned/metadata，且不含 pageBody
  ALL PASS（75 项）

tools/run-tests.ps1
  IpcGen 0/0 | IpcProbe 32 | AgentTools 65 | SessionProbe 48 | LogProbe 22
  ProxyProbe 4 | WebProbe 186 | AnythingRuntimeProbe 47 | AnythingClientProbe 123
  KnowledgeProbe 118 | KnowledgeE2E 75
  720 checks passed in 37.3s
```

### 本阶段解决的实际问题

1. **`GET /v1/workspace/:slug` 的 `workspace` 是数组**。05 文档已写明"来自 `_findMany`，可能是数组"，但 `AnythingClient` 仍按对象反序列化，真实调用直接 `JsonException`。本轮改为 `JsonElement` + 两种形状都能读（`FirstWorkspace`），并由 E2E `[16]` 真实触发验证。
2. **`vector-search` 的返回形状一直是错的**。客户端按 `{sources:[…]}` 解析，上游实际返回 `{results:[{id,text,metadata:{…},distance,score}]}`；此前只有 stub 测试，所以"通过"是假的。现已按上游源码重写并把探针改成真实信封断言。
3. **纯向量检索不该需要聊天 Provider**。上游 `/vector-search` 为复用 `embedTextInput` 去构造聊天 Provider，桌面端默认没有云 Key，于是**永远 500**。补丁 **P-009** 让它在无法构造 Provider 时回退到嵌入引擎。
4. **解析失败被当成异常抛出**。无法解析的文件上游回 `HTTP 500 + {error:"A processing error occurred."}`，客户端原来直接抛 `AnythingApiException`，界面只能显示"HTTP 500"。现在按"文件级失败"返回 `success=false` + 原因；401/403/429 仍然抛（那不是文件的问题）。
5. **`File.Delete` 抢不过 collectors 的文件句柄**。夹具重写用"删旧文件再建"会偶发 `UnauthorizedAccessException`；改为内存内组装后单次 `WriteAllBytes`，不再需要删除。
6. **重复导入的"以下哪个"不确定**。`DocumentIndex` 原来取最早的匹配项，`keep` 之后会指向第一份而不是用户刚处理的那份。改为最新优先，并把 `Record` 的替换项移到队尾，使"最新"有确定含义。
7. **删除选中空间后的空指针**。删除当前空间后 `kbDirty` 仍为 true，下一次选择会先弹"切换确认"，`renderKbSwitchConfirm` 解引用已置空的空间对象。已修（`selectWorkspace` 只在确有选中时确认；`renderKbSwitchConfirm` 容空）。
8. **分页按钮的可用态滞后**。`#kbPrevPage`/`#kbNextPage` 的 `disabled` 只在整体重渲染时设置，翻页后按钮不更新；改为 `renderDocList` 内同步更新。
9. **WebProbe 的断言比实现更宽松**。"解析失败"用例原来用一个 32 字节文本文件，上游能正常解析，断言 `!success || documents==1` 恒真——测了个寂寞。改为真正非 zip 的 `.docx` + 严格断言 `!success`、`documents` 为空、有原因，并因此在产品里发现了第 4 条缺陷。

### 未验证项（不得视为通过）

- 未做 GUI 人工验证：文档库/成员双视图、重复对话框、预览弹窗只在 jsdom 下验证过结构与交互契约，未在真实 WebView2 中看过渲染与滚动。
- 未验证 1000+ 文档的大库：宿主侧筛选/排序/分页是内存操作，每次都要拉整棵树（`GET /documents` 无 folder）；规模上限未测。
- 未验证 `anything.documents.open` 在真实系统里的行为（会调 `Process.Start(UseShellExecute)` 打开原文件），只保证"仅在用户按按钮后才执行"。
- 未验证 URL 采集（`upload-link`）的真实解析效果：客户端与 IPC 已就位，E2E 未覆盖（需要外网可达的页面）。
- 未验证 `prepare.ps1` 从零安装的 sharp 二进制获取：本机 `collector/node_modules/@img/sharp-win32-x64` 已在位且 `require('sharp')` 可用，lockfile 里也是可选依赖（不依赖 install hook），但未做一次干净重装验证。
- `EMBEDDING_MODEL_HOST` 目前只由 `ORBYTIDE_EMBEDDING_MODEL_HOST` 环境变量注入，设置界面留到 07。
- 未做 07 的嵌入指纹与模型缓存治理：当前模型落在 `<dataRoot>/knowledge/anythingllm/storage/models`，首次仍需下载。

### 下一阶段（07）注意事项

1. `DocumentIndex` 只是"提示"，不是真相：库里被外部删除的文档会留下过期条目。07 做"重建索引"时要按真实库内容回填，而不是信任 `document-index.json`。
2. 嵌入指纹要落在**空间维度**，与 `WorkspaceSettings` 互不覆盖；`update-embeddings` 才是真正入库的调用，`vector-count` 增长才算完成。
3. 模型缓存要进设置页并显示体积/来源；`EMBEDDING_MODEL_HOST` 应成为可保存的设置项，而不是只认环境变量。
4. `IngestionService` 的并发上限目前是常量；07 的批量嵌入（`embed-progress` 轮询）接入后需要按引擎能力调。

---

## 08 统一 RAG 对话与来源引用（含资源目录）

日期：2026-12-05
基线提交：`0e6d9cc`（06 文档库与采集）

### 改动

| 文件 | 类型 | 内容 |
|---|---|---|
| `prototype/Rag.cs` | 新增 | `RagMode`(Off/Chat/Query)、`Citation`、`RagOutcome`；`RagPrompt.Build` 把片段围在 `<knowledge_sources>` 里并前置四条规则；`NoReliableSource` 由宿主写拒答 |
| `prototype/RagBridge.cs` | 新增 | 单轮检索编排（工作空间、topN、0.25 阈值、去重）、`chat.retrieval` 状态推送、按轮次记录引用、重新生成时丢弃旧引用 |
| `prototype/ResourceRoot.cs` | 新增 | 一个目录放 IDE 包与嵌入模型：`ORBYTIDE_RESOURCE_ROOT` > `resources.json` > `<dataRoot>/resources`；旧位置自动迁移 |
| `prototype/WorkspaceFileService.cs` | 修改 | `桌面/文档/下载` 等 shell 别名解析（仅当工作区没有同名真实目录）；写外部路径时回报绝对路径；无权写入的错误改为可执行的下一步 |
| `prototype/ChatPipeline.cs` | 修改 | `chat.send` 增加 `rag`/`workspace`；检索在建 prompt 之前；来源注入 system 块；查询模式无来源直接拒答；`CompleteRequest` 落引用 |
| `prototype/ChatHistoryStore.cs` / `SessionBridge.cs` | 修改 | `StoredConversation.Citations`；打开会话时按轮次回放来源；删除/新建会话时清理 |
| `prototype/AnythingClient.cs` | 修改 | `VectorSearchAsync` 支持 `scoreThreshold`（0 = 用工作区设置） |
| `prototype/AnythingEngine.cs` / `IdeServer.cs` | 修改 | 模型与 IDE 包改为资源目录；`EMBEDDING_MODEL_DIR` 注入（P-010）；旧目录一次性迁移 |
| `prototype/FeatureFlags.cs` / `ChatSettingsStore.cs` | 修改 | 新增 `DeveloperMode`；**修复 `features` 节点在保存时被丢弃**（此前关掉的开关会在下次保存后悄悄回到默认） |
| `prototype/Ipc/Contracts.cs` | 修改 | `chat.send` 增 `rag`/`workspace`；新增 `chat.retrieval`、`settings.resources`、`settings.resources.save`、`settings.resources.open`、`settings.developer`；`settings.state` 增 `developerMode` |
| `prototype/web/js/citations.js` | 新增 | 检索状态行、编号来源卡、原文弹窗；分数只在开发者模式显示 |
| `prototype/web/js/chat.js` / `input.js` | 修改 | 输入区知识库开关（关/参考/仅资料）与空间选择；发送携带 `rag` 与 `workspace` |
| `prototype/web/js/chat-messages.js` / `bridge.js` | 修改 | 首字延迟 `思考中… 8.2s` → 出字后切速率 → 结束 3 秒淡出；token 计数与"仅当前窗口"仅开发者模式；历史消息回放来源 |
| `prototype/web/js/knowledge.js` | 修改 | 空状态说明引擎是什么、要等多久、失败怎么办，并给出重试与日志两个出口 |
| `prototype/web/js/models.js` | 修改 | 无可用模型时显示"三步开始"引导卡 |
| `prototype/web/js/panels/settings.js` | 修改 | 资源目录（路径/体积/可写/打开/恢复默认）、开发者模式开关、高级/实验性说明；元数据未同步时隐藏上下文与价格两列 |
| `prototype/web/js/panels/proxy.js` / `status.js` | 修改 | 代理页对缺 `nodes` 的配置做兜底（此前会整页 TypeError）；主界面移除恒为 0 的网络仪表 |
| `prototype/web/index.html` / `styles/panels.css` | 修改 | 知识库开关、引导卡、来源与弹窗样式；状态栏静止时留空 |
| `services/anythingllm/server/utils/EmbeddingEngines/native/index.js` | 修改 | **P-010**：模型缓存读 `EMBEDDING_MODEL_DIR` |
| `services/anythingllm/patches/0010-embedding-model-dir.patch` | 新增 | 见上 |
| `tools/KnowledgeProbe` | 修改 | `[14]` 检索提示词：围栏、规则在前、注入命令留在围栏内、超长截断、总量上限、拒答文案、模式解析 |
| `tools/KnowledgeE2E` | 修改 | `[17]` 真实检索结果直接构 prompt：含夹具答案、来源位置、围栏与编号；无结果时走拒答 |
| `tools/WebProbe` | 修改 | `[13]` 开关默认关、发送携带 rag/workspace、状态行、来源编号与转义、点开原文、开发者模式相关度、空结果不造假；代理段改为"默认不进导航" |
| `tools/AgentToolsProbe` | 修改 | 桌面别名：`桌面/x.md` 不再写进工作区；工作区真有 `桌面` 目录时不被劫持 |
| `tools/run-tests.ps1` | 修改 | 自动把 `ORBYTIDE_RESOURCE_ROOT` 指向 `desktop/resources` |

### 真实命令与结果

```
dotnet run --project tools/KnowledgeE2E            （ORBYTIDE_RESOURCE_ROOT=desktop/resources，模型未重新下载）
  [15] embedding and retrieval      PASS
  [17] the retrieved excerpts become a fenced prompt   PASS
  ALL PASS（81 项）

tools/run-tests.ps1
  IpcGen 0 | IpcProbe 32 | AgentTools 70 | SessionProbe 48 | LogProbe 22 | ProxyProbe 4
  WebProbe 205 | AnythingRuntimeProbe 47 | AnythingClientProbe 123 | KnowledgeProbe 134
  KnowledgeE2E 81
  766 checks passed in 46.6s
```

### 本阶段修掉的真问题

1. **`features` 节点在保存时被丢弃**。`FeatureFlags` 读的是 `chat-settings.json` 的 `features`，但 `PersistedChatSettings` 没有这个字段，任何一次保存（改服务商、加模型）都会把整块开关抹掉。开发者模式一上线就会踩到：关掉后动一下设置又自己开了。
2. **代理页缺 `nodes` 会整页崩**。`paintProxyNodes` 直接读 `config.nodes.length`，配置里没有这个字段时抛 TypeError；代理此前被导航隐藏，所以没人触发过。
3. **`桌面/readme.md` 被当成工作区相对路径**。写入成功但落在 `<工作区>\桌面\`，用户看桌面什么也没有。现在只有工作区没有同名真实目录时才映射到 shell 文件夹，并回报绝对路径。
4. **主界面那个恒为 0 的网络仪表**。它只服务于代理，且任何用户都会读成"坏了"；已移除，流量只在代理页内部显示。
5. **知识库空状态只说"启动服务"**。用户不知道引擎是什么、等多久、失败怎么办；现在三件事都写清楚，并给重试与日志两个出口。
6. **模型表在元数据未同步时显示两列空的"上下文/成本"**。现在同步前直接不显示这两列。
7. **状态栏常驻 `0.0 tok/s` 与账单数字**。改为：首字未出显示 `思考中… 8.2s`，出字后显示速率，结束 3 秒淡出；token 与"仅当前窗口"只在开发者模式。

### 未验证项（不得视为通过）

- **未做真实模型回合**：没有云端 Key，E2E 验证的是"检索 → 围栏 prompt"和"无来源拒答"，模型是否按 `[n]` 引用没有实测。用真实 Key 才可宣称端到端。
- 未在真实 WebView2 中看过引用弹窗与来源卡的渲染；只有 jsdom 结构断言。
- 未验证多空间并发检索：当前一回合只查一个空间，全局 topN 固定 6，没有跨空间去重。
- 未实现"不使用某文档/固定文档"约束（工单 08 第 9 条）。
- 未实现附件"保存到知识库"的二次动作（第 8 条）：附件仍只是临时上下文。
- 嵌入指纹尚未落地（属 07，已把实现交给子 agent 在 `handoff/order-07`）。
- 桌面写入在**从自动化沙箱启动的进程**里仍会被系统拒绝；这是进程令牌问题，产品侧只做到"说清原因 + 给下一步"，没有绕过系统权限。

### 下一阶段注意事项

1. 08 的模型回合必须在有 Key 的环境补一次真实问答，并把"回答含 `[n]` 且 n 指向夹具"写进 E2E。
2. `citationId` 目前按 `c1..cn` 生成，只在一轮内唯一；跨轮对比需要带 turnIndex。
3. 引用目前整段落盘，长文档会撑大会话文件；07 的指纹落地后可只存 location+hash+摘要。

---

## 08 复核修复：文档库布局、引擎未就绪门禁、Node 缺失提示

界面复核（知识库整页截图）暴露了三个问题，都不属于 08 新增代码，但都发生在 08 承诺的页面上。

### 改动

| 文件 | 性质 | 内容 |
|---|---|---|
| `web/styles/panels.css` | 修缺陷 | `#kbDocPane` 不再继承 `.kb-body` 的 `236px 1fr` 栅格，改为单列 flex；`.kb-split>section, .kb-split>aside` 补 `min-width:0`；新增 1180px / 940px 两级降级（双栏变单栏、搜索栏折行） |
| `web/js/documents.js` | 修缺陷 | 引擎未就绪时渲染"未就绪 + 原因 + 重试/日志"，不再渲染读不到类型的导入表单；任务中心保留 |
| `web/js/knowledge.js` | 修缺陷 | `anything.jobs.list` 不再受 `a.ready` 限制（任务是宿主侧的账，引擎挂了也要能看） |
| `AnythingEngine.cs` | 改文案 | `FindNode` 抽出 `NodeCandidates()`；失败信息改为"把 node.exe 放到 <exe 目录>\node.exe（或装 Node.js LTS）后重试" |
| `tools/WebProbe/probe.mjs` | 加断言 | `[14]` 14 项：栅格归属、两级降级规则、引擎未就绪态、就绪后表单回归 |
| `prototype/publish/stage08/node.exe` | 运行时载荷 | 发布目录补上 node.exe（v22.23.4），此前只有 `publish/current` 有 |

### 真问题（截图指向的）

1. **文档库在任何窗口宽度下都是坏的**，不是"窄屏才坏"。`#kbDocPane` 复用了 `.kb-body`（`display:grid;grid-template-columns:236px 1fr`）来拿 `flex:1` 与 `min-height:0`，但整页只有一个 `.kb-split` 子元素：它落进**第一列 236px**，内部再按 `minmax(0,1fr) 268px` 分栏，左栏被算成 0 宽。文字竖排、面板重叠、分页器挤成一列，全部由此而来。
   - 复现方式与判据：jsdom 不做布局，06/08 的 WebProbe 只断言了 DOM 存在，所以 100+ 项检查全过而页面是烂的。修复后补的是"栅格归属"断言（样式表层面），并在日志里记下：**这类缺陷只能靠真实截图发现，不能宣称被测试覆盖**。
2. **引擎挂了，文档库还摆着一个死的导入表单**。"支持的文档类型由本地引擎决定：正在读取…"会永远转下去，按钮全灰但看起来像"能用"。违反 ADR-0008（知识相关界面必须给原因与重试）。
3. **发布目录缺 node.exe，报错只说"找不到 Node.js"**。用户无法据此做任何事。现在直接给路径。

### 真实命令与结果

```
dotnet build -c Debug     0 警告 0 错误
tools/run-tests.ps1       780 checks passed in 126.6s
                          （WebProbe 219，其中 [14] 14 项为本次新增）
```

### 未验证项

- 真实 WebView2 渲染仍只有用户截图为准：1180/940 两级降级的实际观感未在应用内确认。
- `publish/stage08/node.exe` 是手工补进发布目录的；**发布脚本还没把它自动化**（20 阶段随安装器解决，当前先记录在案）。


---

## 07 嵌入提供方、密钥与重建判断（第一半）

子 agent 的交付（`handoff/order-07`，6 个文件）已合并进主工程；合并时按上游源码逐条核对了环境变量名，并补上了它的两个缺口：**没有任何调用点**（等于死代码）与**目录语义含糊**。

### 改动

| 文件 | 性质 | 内容 |
|---|---|---|
| `prototype/EmbeddingRegistry.cs` | 新增（合并） | 提供方归一化、配置读写（原子）、DPAPI 密钥、`ApplyToEnvironment`；`IDictionary<string,string?>` 对齐 `ProcessStartInfo.Environment` |
| `prototype/EmbeddingFingerprint.cs` | 新增（合并） | 指纹计算 + 按 slug 的 `fingerprints.json` + `NeedsRebuild` |
| `prototype/EmbeddingRebuild.cs` | 新增（合并） | None/Incremental/Full 计划与中文解释（纯逻辑，不发请求） |
| `prototype/EmbeddingDiagnostics.cs` | 新增（合并） | 模型/缓存/密钥/可达/延迟；4 秒探测、不鉴权 |
| `prototype/AnythingEngine.cs` | 接线 | `ApplyCommonEnvironment` 调用 `ApplyToEnvironment`，嵌入配置真正变成子进程环境 |
| `prototype/MainWindow.xaml.cs` | 修缺陷 | 引擎改为拿**用户数据根**（此前传 `KnowledgeRoot()`，导致所有路径多一层 `knowledge\knowledge\…`，且模型目录与设置页对不上） |
| `prototype/SettingsBridge.cs` | 新增 | `SendEmbeddingState` / `SaveEmbedding` / `TestEmbeddingAsync` / `RestartAnythingAsync` |
| `prototype/Ipc/Contracts.cs` | 新增 | `settings.embedding`（双向）、`settings.embedding.diagnostic`、`settings.embedding.test`、`anything.restart` |
| `web/js/panels/settings.js` | 新增 | 嵌入模型区块：提供方/模型/地址/密钥/批量、保存、检测、清除密钥、`needsRestart` + 重启 |
| `web/js/panels/messages.js` | 接线 | `settings.embedding` / `.diagnostic` 两个事件 |
| `tools/EmbeddingProbe/` | 新增 | 47 项，链接主工程同一份源码 |
| `tools/run-tests.ps1` | 新增 | 注册 EmbeddingProbe；为它指定可写根；统一按 UTF-8 解码子进程输出 |

### 合并时改掉的真问题

1. **合进来就是死代码**。四个类没有任何调用点：配置不进引擎、设置页看不见、指纹没人写。07 的"配置面"必须落在 `ApplyCommonEnvironment` 上，否则用户改了什么都不会发生。已接线，并用 `KnowledgeE2E` 的 81 项证明"注入后引擎照常启动"。
2. **`dataRoot` 被当成两种东西**。`AnythingEngine` 内部一律 `dataRoot + "knowledge"`（RuntimeDir/StorageDir/CollectorHotDir），而 `MainWindow` 传的是 `<dataRoot>/knowledge`，于是真实路径变成 `knowledge\knowledge\…`；更糟的是 `ModelsDir = ResourceRoot.Models(dataRoot)` 因此指向 `<dataRoot>/knowledge/resources`，与设置页显示的 `<dataRoot>/resources` **不是同一个目录**——设置页会对着一个空文件夹说"模型 0 B"。改为传用户数据根。
3. **探针结果受残留影响**。原实现固定用 `%TEMP%\order-07-selftest`，上一次运行留下的 `fingerprints.json` 会让"损坏 JSON 应记日志"这类断言变成假绿/假红。改为每运行一个 `run-<8位>` 叶子目录。
4. **`EMBEDDING_ENGINE` 拼错静默回落 native**（上游 `default:` 分支）。合并时刻意保留了子 agent 的归一化，并在文档里把它写成陷阱，而不是"容错"。
5. **探针有中文断言但控制台按 GBK 解码**，`run-tests` 里全是乱码。断言标签统一改成英文（与其它 11 个探针一致），并把 `run-tests` 的输出解码固定成 UTF-8，避免下一个中文探针再踩。

### 真实命令与结果

```
dotnet build -c Debug                              0 警告 0 错误
tools/IpcGen --check                               77 events / 95 commands，已同步
tools/run-tests.ps1                                845 checks passed in 60.1s
                                                   （EmbeddingProbe 47，WebProbe 237）
cd tools/KnowledgeE2E && ORBYTIDE_RESOURCE_ROOT=…  81 项全过（真实引擎 + 真实嵌入）
```

### 未完成（第二半）

- **重建没有执行**：`UpdateEmbeddingsAsync` 已存在，但"计划 → 调用 → 回写指纹"这条链没接，界面也没有"重建索引"按钮。07 的门禁（`update-embeddings` 后 vector-count 增长）因此**没有端到端证据**。
- **指纹没有回写点**：`Record()` 目前无人调用；`fingerprints.json` 会一直是空的。
- **分块参数未接**（`TEXT_SPLIT_CHUNK_SIZE` / `TEXT_SPLIT_CHUNK_OVERLAP`），指纹里的 chunk 两列现在恒为默认值。
- 设置页的嵌入区块只有 jsdom 结构断言，真实 WebView2 观感未复看。


---

## 07 第二半：重建执行、指纹回写，以及"分块参数其实改不了"

第一半交的是判断（要不要重建、动几篇），这一半把它变成动作。过程中撞到三个上游事实，每一个都能让"重建成功"变成假话。

### 改动

| 文件 | 性质 | 内容 |
|---|---|---|
| `prototype/EmbeddingRebuildService.cs` | 新增 | 清缓存 → 删旧向量 → 重新嵌入 → 复查总数 → 回写指纹；`Preview()` 不发请求，`RunAsync(force)` 才动数据 |
| `prototype/EmbeddingVectorCache.cs` | 新增 | 上游 `vector-cache/<uuidv5(location)>.json` 的定位与按文档清理（只删清单里的，不整目录清空） |
| `prototype/EmbeddingFingerprint.cs` | 修缺陷 | 容差在 `actual==0` 时不再生效；`chunkSize=0` 语义为"上游默认"，不再钳成 1 |
| `prototype/AnythingRebuildBridge.cs` | 新增 | `anything.embedding.plan` / `.rebuild` 两个入口 + 三句进度 |
| `prototype/web/js/documents.js` | 新增 | 文档库工具条"重建索引…"：先出计划卡（为什么、几篇、上次基线），确认后才发请求；结果给 `before → after` |
| `prototype/web/js/panels/messages.js`·`panels.css` | 接线 | 两个新事件与卡样式 |
| `prototype/Ipc/Contracts.cs` | 新增 | `anything.embedding`(ToWeb) / `.progress`(ToWeb) / `.plan`(ToHost) / `.rebuild`(ToHost) |
| `services/anythingllm/server/endpoints/api/workspace/index.js` | 上游补丁 | **P-011**：`GET /v1/workspace/:slug` 与 `GET /v1/workspaces` 都附带 `vectorCount`（此前 API Key 面拿不到单空间计数，页面于是把"N 向量"一律显示成 0） |
| `tools/KnowledgeE2E` | 加断言 | `[18]` 13 项：删向量 → 数下降 → 判 `VectorCountMismatch` → 增量重建 → 数回到原值 → 指纹回写 → 二次判断干净 |
| `tools/EmbeddingProbe` | 加断言 | 17 项：uuidv5 与上游逐字一致（含中文路径）、清理只删指定文件、容差在 0 时失效、`auto` 分块的稳定与可区分 |

### 三个真问题

1. **`addDocuments` 只插入不删除。** 同一篇文档再嵌一次，库里会同时躺着旧模型与新模型的向量，检索时两代都能被召回。所以重建必须 `deletes` → `adds`，不能只 `adds`。
2. **向量缓存按"文件存在"命中。** `cachedVectorInformation` 的键是 `uuidv5(location, uuidv5.URL)`，缓存里没有模型、没有分块、没有 mtime。换了模型却不清缓存，"重建"会把旧向量灌回去并返回成功。`EmbeddingVectorCache` 与上游用同一个 uuid 算法——探针里拿上游 `uuid` 包算出的两个参考值（ASCII 与含空格的中文路径）逐字比对，因为**键算错时清理是静默失败的**。
3. **容差把"整库被清空"当成误差。** `vectorTolerance=3` 修的是"最后一次写入没跑完"，但一个只有 1–3 个向量的空间被删空时，`|1-0| ≤ 3` 会判成"一致"。现在 `actual==0 && recorded>0` 直接算 `VectorCountMismatch`。这条是 E2E 抓出来的：第一次跑 `[18]` 时 4 项红，全部来自这里。

### 一个必须写下来的边界：分块参数改不了

上一轮我在依赖表里写"分块参数未接"，像是欠了一个配置项。核实后不是：上游没有 `TEXT_SPLIT_*` 环境变量，`text_splitter_chunk_size` / `_overlap` 存在数据库的 SystemSettings 表里，只有管理员会话（`endpoints/admin.js`）能读写，API Key 客户端没有这条路。而"默认值"其实是所选嵌入模型自己的长度上限（`determineMaxChunkSize(null, embedder.embeddingMaxChunkLength)`）——它已经由 provider/model 决定，也已经在指纹里。

所以指纹记 `chunkSize=auto`（哨兵 0），不编一个 1000。编数字会让记录看起来更"完整"，但它与真实配置无关，下次判断就是假的。

### 真实命令与结果

```
dotnet build -c Debug / Release      0 警告 0 错误
tools/IpcGen                         79 events / 97 commands，已同步
cd tools/KnowledgeE2E && dotnet run  94 项全过（[18] 13 项为本次新增，真实引擎 + 真实嵌入）
                                     日志：重建 e2e-xxxx：计划 Incremental，1 篇，清理缓存 1 个
tools/run-tests.ps1                  895 checks passed
```

### 未验证项

- 换**真模型**（OpenAI / Ollama）后的全量重建没有跑过：需要云 Key 或本机 Ollama。当前证明的是"删掉的向量能补回来"，不是"换模型后新旧向量不混"——后者靠的是清缓存与全量重建两条代码路径，只有单元与页面断言，没有真实模型证据。
- 重建是同步调用，几分钟的重建期间页面只有三句进度，没有逐篇进度条（上游 `update-embeddings` 不提供事件流）。
- 设置页的嵌入区块、文档库的重建卡只有 jsdom 断言，真实 WebView2 观感待复看。

---

## 修复：点「发送」没有任何反应（三条静默路径）

日期：2026-12-06
用户现场：选中 `极客智坊 / glm-4.6v-flash`，输入框有字，点发送后界面毫无变化。

### 先查证据，再改代码

宿主日志（`publish/stage08/app-data/logs/app-20261206.log`，16:36–16:40 区间）与 `sessions/` 目录给出的结论是**否定性**的，但它很关键：

| 证据 | 结果 | 含义 |
|---|---|---|
| `Handling WebView2 message failed` | 无 | 路由没有抛异常 |
| `Web UI error`（页面 `window.onerror` 上报） | 无 | 页面没有 JS 异常 |
| `sessions/` 里没有这条消息 | 无落盘 | `chat.started` 从未发出（该事件在 `turns.Add` 之后） |
| `chat.send rejected`（本次新增日志） | 无（修复前无此日志） | 无法区分；正是缺日志才要补 |

三条都不存在，只剩一种解释：**那次点击根本没走到宿主**。页面里唯一能吞掉点击又不留痕的分支，是 `submit()` 里的 `if (requestId) { post('chat.cancel'); return; }`——而宿主当时的 `chat.cancel` 在"没有在跑任何生成"时**不回任何事件**。于是 `requestId` 永远清不掉，之后每一次点击都只是再发一次取消：按钮看起来彻底失灵。

同时确认了另一件事：`极客智坊` 的密钥**存在**（`key=present`，本次新增的启动日志逐 provider 记录有无，不记录内容）。所以不是密钥缺失，也排除了"页面提示没看见"。

### 改动

| 文件 | 内容 |
|---|---|
| `prototype/web/js/input.js` | 生成中按下发送 → 先把这条排队，再发 `chat.cancel`（带 `requestId`），确认停止后自动补发；顺带删掉未在契约里的 `searchOnce` |
| `prototype/web/js/bridge.js` | `chat.error` 在没有气泡时**新建一条失败气泡**（"这条没有发出去：原因"）并给"打开设置"入口；`chat.cancelled` 回来时补发排队的那条 |
| `prototype/web/js/chat-messages.js` | `appendFixAction()`；`showEmpty()` 清掉 `requestId`（新对话不继承死请求号）；`#contextChip` 在空对话/无元数据时隐藏 |
| `prototype/web/js/bridge-work.js` | 代码工作区的安装进度改写到独立的 `#ideStatus`，不再占用 `#connectionStatus`（它曾让安装卡 0% 时聊天状态永远看不见） |
| `prototype/web/index.html`、`styles/base.css` | 新增 `#ideStatus` 槽位与样式 |
| `prototype/web/js/core.js` | 新增 `queuedSendText` |
| `prototype/IpcRouter.cs` | `chat.cancel` 在无生成可取消时也回 `chat.cancelled`——取消必须总有回音 |
| `prototype/ChatPipeline.cs` | 新增 `FailChat()`：所有 `chat.started` 之前的失败都写 `chat.send rejected <id>: <原因>` 再发 `chat.error`；`SendChatCoreAsync` 外层补 `catch`，把工作区/会话落盘阶段的异常也变成可见失败 |
| `prototype/MainWindow.xaml.cs` | 启动日志逐 provider 记录 `key=present|absent` 与 baseUrl（不记录内容） |
| `prototype/Ipc/Contracts.cs` | `chat.cancel` 增加 `requestId` 字段 |
| `tools/WebProbe/probe.mjs` | 新增 `[17]` 15 项断言 |

### 基线命令与真实结果

```
dotnet build -c Debug / Release      0 警告 0 错误
tools/IpcGen                         79 events / 97 commands，已同步
tools/IpcProbe                       ALL PASS（含 chat.cancel 的 requestId 已声明）
tools/WebProbe                       272 项全过（[17] 15 项新增）
tools/run-tests.ps1                  910 checks passed in 145.4s（WebProbe 272、IpcProbe 32、其余不变）
```

### 未验证项

- **原始触发条件没有被复现**：本机 agent 会话里启动 exe 时，第二个 WebView2（代码工作区）在 `EnsureCoreWebView2Async` 处不返回，页面永远不会加载，因此抓不到页面内证据（DevTools 端口能连、`Runtime.evaluate` 一律超时）。上面的结论来自"三条痕迹全无"的排除推理，不是现场复现。
- 修复后**真实模型是否真能发出消息**仍未验证：需要用户点一次。若仍失败，新构建会把原因写进气泡与日志（`chat.send rejected` / `Web UI error`），下一轮就有确凿证据。

---

## 修复：关窗口不管用 / 知识库不会用；新增：通用设置与轨迹页（09 前置）

日期：2026-12-06
用户现场（同一轮反馈）：点关闭按钮窗口不消失；文档库「新建文件夹」建完看不到；不知道本机向量模型是哪来的；设置里没有 DeepSeek Harness 那套通用项；轨迹页要按它的结构嵌进应用。

### 一、关窗口不管用

先测，不猜：

```
Start-Process OrbytideUI.exe
(Get-Process -Id $p.Id).Responding            → True
$p.CloseMainWindow()                          → True（WM_CLOSE 已投递）
6 秒后进程仍在；约 10 秒后才退出
```

日志给出了原因的方向：旧构建里 `WebView2 host initialized`（导航聊天页的那一行）**排在第二个
WebView2 的 `EnsureCoreWebView2Async` 之后**。代码工作区的 WebView2 一旦慢或卡住，聊天页永远
不导航——窗口在、内容是白的、点关闭也要等它。同一份日志里 `Assistant core ready` 之后十秒没有
`WebView2 host initialized`，就是这条路径。

| 改动 | 文件 |
|---|---|
| 聊天页导航提前到助理核心就绪之后，**立即**导航；代码工作区改为后台 `WarmIdeHostAsync`，失败只影响工作区（日志 + `ide.state` 提示），20 秒仍未起来则隐藏它的面板 | `MainWindow.WebHost.cs` |
| `OnClosing` 显式收尾：取消在跑的生成、停工作区、停知识引擎、释放两个 WebView2，并给整个收尾 2.5 秒预算（超出 `Environment.Exit(0)`）；`OnClosed` 主动 `Shutdown()` | `MainWindow.Shell.cs` |
| `ide.state` 契约补 `running` / `installing` / `progress`（页面本来就在读这三个字段） | `Ipc/Contracts.cs` |

实测：同一台机器、同一份构建，`CloseMainWindow` 到进程退出 **0.2 秒**（此前 ≥6 秒，最长十余秒）。

### 二、知识库的三个具体问题

| 症状 | 根因 | 改动 |
|---|---|---|
| 新建文件夹看不到 | 文件夹只出现在一个下拉框里；空文件夹在文档列表里没有任何呈现 | 文档库上方新增文件夹卡片条：全部 / 每个文件夹（带篇数，0 篇写明"空文件夹"）/ ＋新建文件夹；点卡片进入该文件夹。宿主在 `folders` 里补 `count`（`FolderPayload`） |
| 不知道向量模型哪来的 | 设置页只有 provider 名，知识库页面完全不提；native 权重路径从不出现 | 文档库顶部新增一行：提供方（内置/OpenAI/本机 Ollama）· 模型 · 来源 · **本机权重路径** · 权重是否已下载 · 「更换」。数据来自 `settings.embedding` 新增的 `modelPath` / `modelPresent` |
| 普通用户不会用 | 空库只写"文档库还是空的" | 空态改写：说明知识库是什么、向量与 [1][2] 是什么、导入在本地完成，并给唯一动作「选择文件…」；按文件夹/搜索分别给对应的空态 |

### 三、通用设置（对齐 DeepSeek Harness 的语义，不是照抄界面）

新增 `state.prefs`（localStorage `orbytide-ui`，默认值集中在 `PREF_DEFAULTS`）：主题（浅色/深色/跟随系统）、字号 12–18px（仅会话正文）、工作步骤展示（详细/简洁/隐藏）、步骤收起时机（回答结束后/不收起）、收起后显示的回复（全部/仅最终）、繁忙时的发送行为（排队发送/打断并发送）、性能与用量（详细/简洁/隐藏）。每一项都接着真实行为：

- 主题：`applyPrefs()` 写 `data-theme`；`auto` 由 `matchMedia('(prefers-color-scheme: light)')` 决定并监听系统变化。
- 字号：写 CSS 变量 `--msg-font`，`.body` 用它。
- 步骤展示 / 收起 / 回复：轨迹页渲染时真的过滤（隐藏工具行、只留 final 助手行、默认折叠）。
- 繁忙时发送：`queue` 不打断，`chat.done` 到达后自动补发；`interrupt` 取消并在 `chat.cancelled` 后补发。两条路径都不丢输入。
- 性能与用量：`body[data-perf]` 控制状态栏数字。
- 版本：`settings.state` 新增 `version`（程序集信息版本）。

### 四、轨迹页（原生，不是 fork）

`deepseek-ai/deepseek-harness` 是 481 MB 的 Electron/TypeScript 应用，直接搬进来等于在同一窗口里再养一套 WebView2、主题和运行时；这一轮采用的是**按其信息结构原生重写**：宿主把每一轮落成 `sessions/<folder>/trace.json`，页面只渲染磁盘上的事实。

| 层 | 内容 |
|---|---|
| `prototype/Trajectory.cs` | `TrajectoryStep`（system/user/context/assistant/tool）、`TrajectoryTurn`、`TrajectoryBuilder`（截断：系统 8k、上下文/参数 4k、工具输出 4k、助手 20k）、`TrajectoryStore`（原子写、按 requestId 去重、最多 60 轮、清空只删自己的文件） |
| `prototype/ChatPipeline.Trace.cs` | `StartTrace` / `CompleteTrace` / `SendTrajectoryState`、`trajectory.get` / `trajectory.clear` |
| `prototype/ChatPipeline.cs` | 接点：用户原文、附件、检索片段（每条一段上下文）、每轮助手文字（标 `Final`）、每次工具调用（耗时/成功/输出）、取消与失败原因；`chat.started` 之前的失败也留一轮 |
| 页面 | 轨迹页改成按轮分组的 `<details>`：轮次头（模式/时长/调用数/token）+ 步骤行（系统/用户/上下文/助手/工具）；顶部统计条 + 搜索（命中即展开）+ 清空；进入页面先 `trajectory.get`，落盘后清掉页面的"进行中"临时事件 |

许可：`prototype/licenses/deepseek-harness-LICENSE.txt`（MIT，Copyright (c) 2026 DeepSeek）随包分发；本程序**没有复制其源码**，只采用了公开可见的信息组织方式与设置项命名。

### 五、顺手修掉的一个真缺陷

出口白名单里 `DETAILS` 只允许 `open`，`class` 会被剥掉——`<details class="think">` 与新的轨turn
卡片都因此失去样式，而 DOM 上完全看不出来。已放行 `DETAILS: class/open`、`SUMMARY: class`。

### 六、基线命令与真实结果

```
dotnet build -c Debug / Release        0 警告 0 错误
tools/IpcGen                           80 events / 99 commands，已同步
tools/IpcProbe                         ALL PASS
tools/WebProbe                         302 项（[18] 新增 26 项：设置项真的改变界面、字号/主题生效、
                                       轨迹渲染/过滤/统计/清空/请求落盘、排队发送不丢输入）
tools/TrajectoryProbe                  24 项（截断、final 标记、去重、60 轮上限、隔离、取消/失败、清空）
tools/run-tests.ps1                    964 checks passed in 89.9s
CloseMainWindow → 进程退出             0.2 s（修复前 ≥6 s）
```

### 七、未验证 / 未做

- **真实渲染没有复看**：本会话里 WebView2 的调试目标 `url` 为空、`Runtime.evaluate` 一律超时（页面主线程不处理消息），所以截图与页面内证据都拿不到；上面的界面结论来自 jsdom 断言与代码路径，真实长相需要你打开 exe 确认。
- **没有做源码级 fork**：481 MB Electron 工程整体并入会改写 15 阶段的原生 UI 设计系统，需要单独决策。本轮只native重写了「通用设置」与「轨迹」两个面。
- 语言（仅中文）、更新渠道（本构建无自动更新）没有做成可选项：没有第二种语言、没有更新器，做成下拉框就是假开关。

## 2026-12-06 18:20 反馈四连：浮动卡、轨迹空白、排队可见、开发者模式没生效

### 一、右下角「正在接收回答」浮动卡（删除）

`index.html` 去掉 `#dlPill` 整块，`status.css` 删掉整组 `.dl*` 规则，`chat-messages.js` 删掉 `dlStart/dlTick/dlFinish/dlHide/startCompactPill` 与两个监听。

取消能力没有跟着消失：生成中发送键变成方形停止键（`setSendBusy`），点击只发 `chat.cancel`（先 `preventDefault` 拦下表单提交，否则会被当成"又发一条"排队）；`Esc` 同义。`bridge.js` / `bridge-work.js` / `models.js` 里原来的调用点改成状态栏一句话，数字只在开发者模式下出现。

### 二、轨迹页有统计、正文却"还没有轨迹"——是真丢数据

根因不在页面：`TrajectoryTurn.Steps` 是**只读集合**，System.Text.Json 序列化写得出来、反序列化填不回去。而 `TrajectoryStore.Record` 是"读旧文件 → 追加 → 整份写回"，所以第二轮落盘时把第一轮的 `Steps` 写成了 `[]`。

真实证据（用户机器上的 `publish/stage08/app-data/sessions/2026-12-06 17-57-31-新对话/trace.json`）：4 轮里前 3 轮 `steps=0`，只有最后 17:59 的 Agent 轮保留 5 个步骤。统计条里的"4 轮 / 5 次调用 / 10k tok"来自有 setter 的计数字段，所以看起来一切正常。

修复：`Steps` 加 setter，派生标志 `IsEmpty` 加 `[JsonIgnore]`。`TrajectoryProbe` 补往返断言（`steps survive the round trip` / `the round trip keeps step kinds and text`），24 → 26 项——只断言轮次数正是这条链路上漏掉的东西。

已经丢掉的旧轮次步骤找不回来（文件里就是空的）；最后一轮会正常显示。

顺带：如果"工作步骤展示"被设成「隐藏」把步骤全过滤掉，页面现在说"步骤被当前的展示设置隐藏了"，不再谎称"还没有轨迹"。

### 三、排队发送的信息只有两秒 toast

输入框上方新增一行 `#queueBar`：`排队中` + 那条文字（超长省略、hover 看全文）+ 三个动作。

- **立即发送**：先 `chat.cancel`，等 `chat.cancelled` 回来由 `flushQueuedSend` 补发（不并发两条流）。
- **编辑**：把人放回输入框，队列清空。
- **取消**：直接丢弃并说明"不会再发出"。

`WebProbe [17]` 新增 6 项：行可见、编辑回填、取消生效、立即发送只 cancel 不 send、停止键出现/回退。

### 四、开发者模式确实没落实

两处硬伤：

1. `renderSettings()` 只重建模型页，从不重建通用设置页。宿主已经保存并回了 `settings.state`，按钮还写着"当前：关闭"——截图里 toast 是"已开启"，面板是"关闭"，就是这个。改为按 `settingsPage` 重建当前分页。
2. 开关只控制了两个 span。代理块、数据位置、运行诊断、性能与用量、会话下方的账单摘要（`#summary`）、状态栏数字，全部散在别处、永远可见。

现在开发者模式是唯一闸门，关着时：`性能与用量` 行不渲染、`高级/实验性` 与 `数据位置` 换成一句说明、`运行诊断` 不渲染、`#summary` 隐藏、`body[data-perf]` 强制 `hide`；打开后全部回来。`WebProbe [18]` 新增 13 项覆盖两个方向。

### 五、基线

```
dotnet build -c Debug / Release        0 警告 0 错误
tools/IpcGen                           80 events / 99 commands
tools/WebProbe                         321 项（[17]+6、[18]+13）
tools/TrajectoryProbe                  26 项
tools/run-tests.ps1                    985 checks passed in 83.2s
```

### 六、发布与一个必须知道的前提

旧实例（PID 41320，你正在用的那个窗口）锁着 `publish/stage08/OrbytideUI.dll`，并且它持有 `Local\OrbytideUI.Instance` 互斥——此刻双击任何新 exe 都只会把旧窗口叫到前台，不会启动新版本。

所以本次发布到 **`prototype/publish/stage09`**（stage08 的完整副本 + app-data 一起带过去 + 删掉陈旧的 `instance.pid`）。**先关掉旧窗口**，再从 stage09 启动。

### 七、未验证

真实渲染仍未复看：本会话 WebView2 调试目标不可用。需要你打开 exe 看四处：轨迹页（现在应该列出最后一轮的系统/用户/上下文/助手/工具）、输入框上方的排队行、生成中的方形停止键、通用设置里开发者模式开/关的显隐差。

## 2026-12-06 20:40 DeepSeek Harness 接缝：能接，但接成聊天引擎是倒退

交接文件（`dsh聊天fork-交接.md`）留下的下一步是"回云主机看 install、构建、落 Windows 项目"。这次没有云主机的 `vm` 通道可用，于是从两头把它做实：本机把 dsh 装起来跑真实一轮，同时把桥写成产品代码。

### 一、实测（不是推测）

用 npm 上的 `@deepseek-ai/dsh@0.2.2-rc.5` + Node 24.23.0：

| 项 | 数值 |
|---|---|
| 冷启动 `--help` | 21.1 s |
| 一次 run（缺 Key，直接报错） | 7.8 s |
| 真实一轮（Ollama `deepseek-r1:8b`） | 98.4 s，思考与回答各一整块 |
| 续会话第 2 轮（`--session-id`，命中 prompt cache） | 38.8 s |
| `node_modules` | **1.4 GB**，338 个 `@deepseek-ai/*` |
| 上游源码 tarball（`ghfast.top` 镜像） | 51.8 MB，解压 254 MB |

关键发现：**`--json` 是提交点投影，没有逐 token 流**。源码 `packages/bundle/headless/src/json-stream.ts` 订阅 `session/event`，只在 `assistant/message` 提交时把 `text`/`thinking` 整块写出。所以"接上 dsh 就能流式"是错的，接成聊天引擎等于把现在能逐字出的对话换成"安静 90 秒然后整段出现"。

### 二、桥（代码）

- `prototype/DshEngine.cs`：定位运行时、起子进程、读 NDJSON、取消杀树、会话号落盘；
- `prototype/DshEvents.cs`：纯函数解析器（一行 → 一个事件），真实运行抓的 8 行作为常量；
- `prototype/ChatPipeline.Dsh.cs`：与原生路径共享外壳（会话目录、轨迹、RAG、chat.* 事件），只替换中间一步；
- `ChatPipeline.SendChatAsync` 分流：`ShouldUseDsh(mode)` = 设置为 dsh **且** Agent/搜索 **且** 运行时存在；
- `settings.chatEngine`（新命令）+ `settings.state.chatEngine/dsh`；通用设置新增「任务引擎」一节；
- `chat.cancel` 同时取消 dsh（先到先得，另一个是空操作）。

三个坑，都写进了 API_MAP：

1. `--patch` 必须排在内层参数之前，否则 `unknown option '--patch'`（探针 `[4b]` 红过）；
2. 失败一轮没有 `error` 事件，只有 `final.reason.kind=error` + 空文本；
3. 同一会话只能有一个写者 → 第二次并发直接拒绝，不排队。

### 三、设置页必须能说"为什么点不了"

「Agent 与搜索模式」两个按钮 + 三行说明：只影响哪两种模式、dsh 的回答按步提交（代价）、
以及不可用时的原因与安装路径（`node.exe` + `node_modules/@deepseek-ai/dsh` + `routes.patch.yml`）。
运行时信息与"当前选了谁"无关——选着原生的人同样有权知道另一个为什么点不了。

### 四、基线

```
dotnet build -c Debug / Release        0 警告 0 错误
tools/IpcGen                           80 events / 100 commands
tools/WebProbe                         330 项（[19]+8）
tools/DshEngineProbe                   37 项（新，含真子进程）
tools/run-tests.ps1                    1031 checks passed in 137.7s
```

`DshEngineProbe` 的 `[4b]` 是对**真 dsh** 的用例（`ORBYTIDE_DSH_REAL` 指向运行时），本机跑过：
42.7 s、两字回答、usage 正常、事件序列与文档一致。

### 五、没有做的

- 没有签入 vendor 子集，也没有在 Windows 上跑通 `pnpm install && build`；现在用的是 npm 上
  同版本的**已构建产物**。所以准确说法是"接缝完成、对着真运行时验证过"，"源码级 fork"仍是待办。
- `chat.compact` 与 RAG 注入没接给 dsh：两条压缩链路同时开会变成两个写者。
- dsh 模式没有把本应用的权限表映射过去，工具确认不弹窗——设置页已如实写明。

## 2026-12-06 20:55 白盒复用：把 dsh 的会话日志与计时流搬进来，聊天也换到这条日志上

用户的要求很直接：**把轨迹记录、事件流那部分源码抠出来贴进项目，轨迹与聊天底层留下，嵌进界面**。

### 一、先确认能搬什么

上游是 TypeScript，我们是 C#：`.ts` 贴不进 `.cs`。所以做的是逐语义移植，来源与对照写在
`SESSION_LOG.md`，每个文件头标上游路径与 MIT 指向。搬的是**存储契约**，不是文本。

### 二、搬进来的（新增 `prototype/Session/`，6 个文件）

| 文件 | 来源 | 搬的是什么 |
|---|---|---|
| `SessionFormat.cs` | `types.ts`、`filename.ts`、`json.ts` | 头行字段、版本 4、`session.vN.jsonl` 命名 |
| `SessionEvent.cs` | `types.ts`、`known-event-types.ts` | 事件信封、`surfaceOp`、66 条词汇表、`ignorable` 拒绝策略 |
| `AssistantStream.cs` | `llm/src/assistant-stream.ts` | 增量压缩（`time0`/`dt[]`/`texts[]`）、展开、TTFT |
| `SessionLog.cs` | `session.ts`、`persistence-jsonl/format.ts`、`repair.ts` | 追加即提交、`seq` 连号、截断尾只丢不补 |
| `SessionSurface.cs` | `core/session/src/surface.ts` | surface 折叠、`replace` 遮蔽声明校验、消息推导 |
| `SessionChat.cs` | （我们的投影） | 日志 → 聊天气泡条目 |

### 三、聊天也换了

- `TrajectoryStore.Record` 不再读写 `trace.json`，而是把一轮投影成一批事件追加进日志。
- 新增 `chat.transcript`：宿主从日志推导气泡（含工具 chip 与首字延迟），界面在**打开对话/启动**时重画。
  `reason=turn` 的推送只更新缓存——刚流完的气泡带着引用角标与操作按钮，重画会把它们丢掉。
- 轨迹页的助手步骤多两个数字：「首字 820 ms · 37 增量」，来自磁盘上的计时流。
- 升级兼容：没有新日志但留有 `trace.json` 的对话，照旧读得出来。

### 四、三个真缺陷（探针红过，已修）

1. `seq` 与 `events.Count` 混用：跳过一个 `ignorable` 事件后，整份日志被判"不连号"。改为独立 `nextSeq`。
2. `JsonNode.ToJsonString(options)` 缺 `TypeInfoResolver`，第一次追加就抛；补上并显式 `UnsafeRelaxedJsonEscaping`。
3. token 没进日志（`0/0`）：原实现给每条助手消息写 `usage:0`。改为把整轮合计挂在最后一条助手消息上。

### 五、基线

```
dotnet build -c Debug / Release        0 警告 0 错误
tools/IpcGen                           81 events / 101 commands
tools/TrajectoryProbe                  53 项（原 26）
tools/WebProbe                         339 项（新增 [20] 7 项）
tools/run-tests.ps1                    1067 checks passed in 120.7s
```

### 六、还没做

- **请求装配仍用 `chat.json` 的 turns**：图片、附件、引用都在那一份里。`deriveMessages()` 已能产出
  等价消息序列，切过去是下一步。
- **没有写入 `replace` 压缩替换**：折叠与校验实现了，产品里还没有路径用它。
- **没有代际迁移链**：只读 v4，读到更老的明确拒绝。
- 真实渲染仍未复看（本会话 WebView2 调试目标不可用）：需要你打开 exe 看轨迹页的「首字/增量」与
  重启后的聊天气泡。
