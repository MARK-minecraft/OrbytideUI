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
