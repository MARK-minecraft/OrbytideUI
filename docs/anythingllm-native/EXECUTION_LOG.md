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
