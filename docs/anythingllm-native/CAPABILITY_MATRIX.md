# AnythingLLM 能力矩阵（1.20.0 → OrbytideUI 原生整合）

状态：01 审计产出，2026-12-05；02 交付内置引擎与补丁；03 交付双进程托管与自动初始化；04 交付类型化客户端与严格 IPC 契约；05 交付原生空间管理；06 交付文档库、采集与任务中心；08 交付统一 RAG 对话与来源引用（07 由子 agent 在 `handoff/order-07` 实现，未合并）（见下方各阶段"交付状态"）。基准：`anything-llm-master` 快照 + `desktop@e3fec7c`。
本表是交付追踪的唯一清单：每行必须有"决策 + 阶段"，不允许出现"其他"。


## 08 交付状态（2026-12-05）

聊天页成为唯一对话入口：检索在宿主编排，生成仍走 OrbytideUI 的 ChatPipeline（流式、停止、重试、成本、历史、工具全部保留），没有第二套 Anything 聊天设置。

| 项 | 实测结果 | 状态 |
|---|---|---|
| 知识空间选择 | 输入区“知识库：关/参考/仅资料”三态 + 空间下拉；默认关，普通聊天不检索 | 已落地 |
| 检索编排 | 一回合一次 `vector-search`，topN=6、`scoreThreshold=0.25`，按 location+正文前缀去重 | 已落地 |
| 检索状态 | `chat.retrieval` 的 `searching/found/empty/error` 四态，先于首个 token 到达 | 已落地 |
| 注入方式 | 片段围在 `<knowledge_sources>`，规则在前；资料中的命令被明确声明为不可执行 | 已落地 |
| 预算 | 单段 ≤1800 字符、总量 ≤9000 字符、最多 6 段；历史与附件预算不变 | 已落地 |
| 引用模型 | `citationId/docPath/title/chunkSource/url/score/text`，按轮次存进 `StoredConversation.Citations` | 已落地 |
| 重开历史 | `conversation.opened` 按轮次回放来源；文档后续被删也不影响当时记录 | 已落地 |
| 查询模式拒答 | 无来源时由宿主写拒答（说明原因与下一步），不调用模型 | 已落地 |
| 生成中展示 | 首字前 `思考中… Ns`，出字后切 tok/s，结束 3 秒淡出；静止留空 | 已落地 |
| 开发者模式 | 默认关；token 计数、模型地址、相关度、注入正文仅开启后显示 | 已落地 |
| 重新生成 | 先丢旧引用再重跑，避免“新回答 + 旧来源” | 已落地 |
| 模型真实回合 | 无云端 Key，**未验证模型按 `[n]` 引用**；只验证了检索→围栏 prompt 与拒答 | 未验证 |
| 多空间检索 | 一回合只查一个空间，无跨空间去重 | 未实现 |
| 文档级约束 | “不使用某文档/固定文档”未实现（工单 08 第 9 条） | 未实现 |
| 附件入库 | 附件仍是临时上下文，“保存到知识库”二次动作未接（第 8 条） | 未实现 |
| 嵌入指纹 | 属 07；子 agent 在 `handoff/order-07` 实现，未合并 | 07 |
| 资源目录 | `resources\\{ide,models}` 一个目录放两样大文件；可设、可打开、可恢复默认；`ORBYTIDE_RESOURCE_ROOT` 优先 | 已落地 |
| 文档库布局 | 已修：不再继承 `.kb-body` 的 236px 栅格（此前任何宽度下左栏被压成 0，文字竖排）；1180/940 两级降级 | 已落地（真实渲染待用户复看） |
| 引擎未就绪的文档库 | 已修：显示原因 + 重试/日志，不再摆读不到类型的导入表单 | 已落地 |

## 07 交付状态（2026-12-06）

嵌入提供方的配置面、密钥存储、诊断、指纹、重建执行与回写已全部落地：`tools/EmbeddingProbe` 64 项（纯逻辑 + 真实 DPAPI + 真实临时目录）与 `tools/KnowledgeE2E [18]` 13 项（真实引擎）通过。

| 项 | 实测结果 | 状态 |
|---|---|---|
| 提供方选择 | native / openai / ollama / openai 兼容；未知值归一化为 native 并记日志 | 已落地 |
| 密钥存储 | DPAPI（当前用户）→ `knowledge/embedding/keys/<provider>.bin`；无读密钥接口，日志不含明文（探针断言） | 已落地 |
| 环境变量翻译 | 四组映射逐条核对上游源码（ADR-0013 表）；空值不写、不碰无关变量 | 已落地 |
| 引擎接线 | `AnythingEngine.ApplyCommonEnvironment` 调用 `ApplyToEnvironment`；真实引擎启动不受影响（`KnowledgeE2E` 81 项仍全过） | 已落地 |
| 设置页 | 提供方/模型/地址/密钥/批量、保存、检测（可达+延迟+模型+密钥）、清除密钥、`needsRestart` 提示与"重启知识引擎" | 已落地（真实渲染待复看） |
| 指纹 | SHA-256(schema,provider,model,baseUrl,dimensions,chunkSize,chunkOverlap)，按 slug 落 `fingerprints.json`，原子写 | 已落地（未回写：没有调用点） |
| 重建判断 | `ModelChanged` / `ChunkingChanged` / `VectorCountMismatch` / `Unknown` + None/Incremental/Full 计划与中文解释 | 已落地（计划未被执行） |
| 诊断 | 模型是否在、缓存占用、密钥是否可用、地址可达与延迟；4 秒超时、不鉴权、不泄露密钥 | 已落地 |
| 重建执行 | `EmbeddingRebuildService`：清缓存 → 删 → 嵌 → 复查 → 回写；文档库工具条"重建索引…"先给计划再执行，支持"无需重建时强制整库重来" | 已落地 |
| 指纹回写 | 重建成功后 `Record()` 写入复查到的总数；判断一致的首次索引也会落基线 | 已落地 |
| 分块参数 | 上游**没有** `TEXT_SPLIT_*` 环境变量：值在 SystemSettings 表（`text_splitter_chunk_size/_overlap`），只有管理员会话能读写。宿主记 `chunkSize=auto` 哨兵，不编数字 | 已明确（不可配置，已写进 ADR-0015） |
| 向量数可恢复 | 真实引擎：删掉一篇的向量 → 数量下降 → 判断为 `VectorCountMismatch` → 增量重建 → 数量回到原值；缓存文件按上游 uuid 命名并被清掉（`KnowledgeE2E [18]`） | 已落地并证实 |

## 06 交付状态（2026-12-05）

文档库、采集与任务中心已落地。真实引擎 E2E（`tools/KnowledgeE2E`）75 项、宿主侧规则探针（`tools/KnowledgeProbe`）118 项、页面契约（`tools/WebProbe[11][12]`）全部通过（06 交付时的计数；08 追加 6 + 16 项后为 81 / 134，见下节）：

| 项 | 实测结果 | 状态 |
|---|---|---|
| 导入本地文件 | `POST /document/upload`，读 `success`/`error`/`documents`；解析失败回 `success=false` + 原因，不再是"HTTP 500" | 已落地 |
| 导入到文件夹 | `POST /document/upload/:folder`；`addToWorkspaces` 传 slug 数组 | 已落地 |
| 原始文本 | `POST /document/raw-text`；标题由上游 slug 化（实际行为，界面照实显示） | 已落地 |
| URL 采集 | `POST /document/upload-link` 客户端与 IPC 就位；**未做真实外网 E2E** | 已接线，未验证 |
| 文档库列表 | `GET /documents` 整棵树 → 宿主侧筛选/搜索/排序/分页 | 已落地 |
| 文件夹视图 | `GET /documents?folder=X` 扁平分页（`documents`/`totalCount`/`hasMore`） | 已落地 |
| 文件夹增删移 | `create-folder`/`remove-folder`/`move-files` | 已落地 |
| 文档删除 | `DELETE /system/remove-documents`；同时清掉宿主指纹，避免"已删还被判重复" | 已落地 |
| 文档固定/监视/缓存 | 徽标展示 `pinned`/`watched`/`cached`；`update-pin` 按文档路径操作 | 已落地 |
| 重复导入 | 宿主 SHA-256 + 名称/大小指纹；逐文件 跳过/保留副本/重新嵌入 | 已落地 |
| 空间成员视图 | `GET /workspace/:slug` → `documents`；显示所属空间数与"移出空间" | 已落地 |
| 宿主侧预览 | 读 `custom-documents/*.json` 的 `pageContent`，拒绝路径穿越，超 12 万字符截断并标注 | 已落地 |
| 打开原文件 | 只在用户按键后 `Process.Start(UseShellExecute)`；无原文件时不给按钮 | 已落地 |
| 任务中心 | 状态机含 `Queued/Running/Interrupted/Cancelled/Failed/Completed`，可筛选、可展开错误、可重试、可取消 | 已落地 |
| 并发上限 | `ConcurrencyGate`（真实信号量，非注释） | 已落地 |
| 解析即嵌入 | 未接：06 只做"解析 + 入空间（可仅嵌入）"，批量进度留 07 | 07 |
| 嵌入进度轮询 | 未接：`embed-progress` 是轮询不是推送 | 07 |
| 大库规模 | 每次拉整棵树在内存筛选；未测 1000+ 文档 | 未验证 |

## 05 交付状态（2026-12-05）

原生知识空间管理已落地（`tools/WebProbe` 31 项 + `tools/AnythingClientProbe` 6 组 CRUD 契约测试）：

| 项 | 实测结果 | 状态 |
|---|---|---|
| 空间列表 | `GET /workspaces` → typed `items`；支持名称/slug 过滤、200 行大列表渲染 | 已落地 |
| 新建空间 | `POST /workspace/new`，中文名直传；空名在 UI 侧拒绝 | 已落地 |
| 空间详情 | `GET /workspace/:slug` → 名称、向量数、会话数、设置草稿 | 已落地 |
| 重命名与设置 | `POST /workspace/:slug/update`，只下发用户实际改动的字段 | 已落地 |
| 删除 | `DELETE /workspace/:slug`；界面二段确认，明示「删除空间及其聊天与向量，不删全局文档库文件」 | 已落地 |
| 设置表单字段 | name/openAiTemp/openAiHistory/openAiPrompt/queryRefusalResponse/chatMode/topN/similarityThreshold/vectorSearchMode（均经源码核实） | 已落地 |
| 草稿与 dirty | 输入即标脏并实时刷新保存/重置按钮；重置回滚到服务端值 | 已落地 |
| 迟到响应 | open/update/search 均带 `requestId` 序号，旧响应只合并列表不覆盖草稿 | 已落地 |
| 无 slug 输入 | 界面只用可读名称，slug 仅作内部主键显示 | 已落地 |
| 无原始 JSON | 详情面板不输出 JSON 字符串，字段逐项渲染 | 已落地 |
| 空间固定 | **上游无此能力**（`pinned` 只在 `workspace_documents`），已移除而非伪造 | 不适用 |

## 03 交付状态（2026-12-05）

`AnythingEngine` 状态机 + 双进程托管已落地并实测（`tools/AnythingRuntimeProbe` 42 PASS + `tools/smoke-headless.ps1` 7 PASS）：

| 项 | 实测结果 | 宿主侧状态 |
|---|---|---|
| server + collector 双进程 | 均被 `ProcessJob` 托管，探针 E2E 达 `Ready`（server+collector 均健康） | 已接线（`AnythingEngine.TryStartChildren`） |
| 服务绑定（P-001） | 只监听 `127.0.0.1` | 已接线：`SERVER_HOST`/`COLLECTOR_HOST=127.0.0.1` |
| 静态前端托管（P-002） | `HEADLESS=true` 下 `GET /` 404 | 已接线：引擎设 `HEADLESS=true` |
| Swagger UI | `DISABLE_SWAGGER_DOCS=true` 下 404 | 已接线 |
| 数据库初始化 | `seed-bootstrap.mjs` migrate deploy + seed 成功 | 已接线：`EnsureInitialisedAsync` 自动跑，幂等 |
| API Key 自动生成 | `uuid-apikey` 建 Key，AES-GCM + DPAPI 保护，不落明文 | 已接线：`SetApiKey`/`LoadKey` |
| 安装目录干净 | `server/storage` 为 junction、`server/.env` 不存在（P-003 兜底） | 已接线：`RedirectStorageIntoDataRoot` |
| 遥测默认关 | `DISABLE_TELEMETRY=true` | 已接线（未抓包验证） |

结论：运行时不再暴露 0.0.0.0、不再托管空首页、不再要求用户手工粘 Key；首次需要知识能力时自动 Ready。

## 04 交付状态（2026-12-05）

类型化通信底座已落地（`AnythingClient` + DTO + SSE 解码器），原始 JSON 字符串与网页入口彻底移除：

| 项 | 实测结果 | 状态 |
|---|---|---|
| 类型化客户端 | `AnythingClient` 复用单个 HttpClient、懒读 Key、统一错误模型、stub 契约测试 | 已落地 |
| 强类型 DTO | `Workspace`/`CitationSource`/`VectorSearchResult`/`UploadResult`/`ApiError` 等，字段可空性与上游一致 | 已落地 |
| SSE 增量解码 | 逐字节分片、多行 data、CRLF、[DONE]、断流 Flush 均通过契约测试 | 已落地 |
| 前端载荷去 JSON | `anything.workspaces/search/uploaded` 改为 `items`/`itemsCount`/`ok`/`error`/`requestId` | 已落地 |
| 网页通路移除 | `anything.open`/`uiUrl`/`port`/`OpenAnythingUi`/手工 Key 全部删除，IpcProbe 禁则回归 | 已落地 |
| 错误可区分 | 400/401/403/404/409/422/429/500 分别可辨，success=false 不误判 | 已落地 |

## 02 交付状态（2026-12-05）

内置引擎已落 `desktop/services/anythingllm/`（server 560 + collector 67 文件，源码树 SHA-256 记录在 `UPSTREAM.json`），三个补丁已应用并通过 `tools/smoke-headless.ps1` 实测：

| 项 | 实测结果 | 宿主侧状态 |
|---|---|---|
| 服务绑定（P-001） | server 与 collector 均只监听 `127.0.0.1` | 未接线：`AnythingManager` 尚未设置 `SERVER_HOST`/`COLLECTOR_HOST`（03） |
| 静态前端托管（P-002） | `HEADLESS=true` 下 `GET /` 返回 404 | 未接线：宿主尚未设置 `HEADLESS`（03） |
| Swagger UI | `DISABLE_SWAGGER_DOCS=true` 下 `/api/docs/` 返回 404 | 未接线（03） |
| 数据库初始化 | `prisma migrate deploy` 40 条迁移 + seed 成功 | 未接线：仍依赖 `server/storage/anythingllm.db` 硬编码路径（03） |
| 依赖可复现 | `yarn install --frozen-lockfile --production --ignore-scripts` + `prisma generate` 成功 | 已可重复执行 |

结论：补丁本身已验证有效，但**产品运行时仍会暴露 0.0.0.0 并托管空首页**，直到 03 把环境变量与双进程托管接上。下表"现状"列描述的仍是当前产品行为。

## 统计

- 路由总数 **282**：公共 `/api/v1/**` **70** 条（API Key），内部 `/api/**` **212** 条（JWT/session），另有 WS `/api/agent-invocation/:uuid`。
- 模块 23 个：admin、agentFileServer、agentFlows、agentSkillWhitelist、agentWebsocket、browserExtension、chat、communityHub、document、embedManagement、invite、mcpServers、memory、modelRouter、scheduledJobs、system、telegram、themePalettes、utils、webPush、workspaceThreads、workspaces、workspacesParsedFiles。
- LLM provider 41 个（`server/utils/helpers/index.js` 的 provider 分支）；嵌入引擎 14 个；向量库 10 个（`vectorDbProviders` 目录 11 项，含 `base.js`）；Agent 插件 21 个；collector 路由 7 条、解析器 9 类（pdf/docx/xlsx/epub/mbox/audio/image/txt/office-mime）。

## 图例

| 标记 | 含义 |
|---|---|
| 直接 | 有稳定公共 API，OrbytideUI 直接调用并渲染自有 UI |
| 适配 | 有 API 但语义需要包装（分页、部分成功、SSE 翻译、字段映射） |
| 不适用 | 单用户桌面场景无意义或与硬约束冲突 |
| 暂缺 | 上游无公共 API，需补丁或内部适配器（须在 API_MAP 登记） |
| 风险 | 现状或上游存在安全/隐私缺陷，必须先修 |

## A. 知识空间（工作区）

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| 工作区创建 | `POST /api/v1/workspace/new` | 无 | 直接 | 05 |
| 工作区列表 | `GET /api/v1/workspaces` | 有（类型化 `Workspace[]`） | 适配：DTO 化（04 完成类型化，05 做 UI CRUD） | 04/05 |
| 工作区详情 | `GET /api/v1/workspace/:slug` | 无 | 直接 | 05 |
| 工作区改名/设置（温度、阈值、topN、系统提示、chatProvider/Model） | `POST /api/v1/workspace/:slug/update` | 无 | 直接 | 05/09 |
| 固定工作区 | `POST /api/v1/workspace/:slug/update-pin` | 无 | 直接 | 05 |
| 删除工作区 | `DELETE /api/v1/workspace/:slug` | 无 | 直接 + 二次确认 | 05 |
| 删除保护 | `workspaceDeletionProtection.js` | 无 | 适配：删除前要求输入名称 | 05 |
| 模型能力探测 | `GET /api/v1/workspace/:slug/llm-capabilities` | 无 | 直接（决定是否显示 Agent/工具） | 05 |
| 推荐问题 | `GET/POST /api/v1/workspace/:slug/suggested-messages` | 无 | 直接（可延后到 15） | 05 |
| 工作区统计（文档数/向量数） | `GET /api/v1/system/vector-count` + documents | 无 | 适配 | 18 |

## B. 文档库与采集

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| 上传本地文件 | `POST /api/v1/document/upload` | 已落地（06）：读 `success`/`error`/`documents`，解析失败回 `success=false` + 原因 | 适配：HTTP 200 仍可能 `success=false`，按字段判成败 | 06 |
| 上传到指定文件夹 | `POST /api/v1/document/upload/:folderName` | 已落地（06） | 直接 | 06 |
| URL 采集 | `POST /api/v1/document/upload-link` + collector `/process-link` | 已接线（06），**未做真实外网 E2E** | 适配：异步，需轮询 `document-processing-status` | 06 |
| 原始文本 | `POST /api/v1/document/raw-text` | 已落地（06）；标题被上游 slug 化 | 直接 | 06 |
| 数据连接器（GitHub/GitLab/Obsidian/网站抓取） | 1.20 无独立 REST；社区 Hub 仅分发脚本（`communityHubDownloadsEnabled.js`） | 无 | 暂缺：先做 URL/文件夹两类，连接器留到 12 评估 | 06/12 |
| 文档列表与分页 | `GET /api/v1/documents`（`?folder=`、`?page=`） | 已落地（06）：整棵树取回，宿主侧筛选/搜索/排序/分页 | 适配：游标式分页 | 06 |
| 按文件夹列出 | `GET /api/v1/documents/folder/:folderName` | 已落地（06）：`?folder=` 扁平分页 | 直接 | 06 |
| 文件夹创建/删除/移动 | `POST /api/v1/document/create-folder`、`DELETE /remove-folder`、`POST /move-files` | 已落地（06） | 直接 | 06 |
| 文档删除 | `DELETE /api/v1/system/remove-documents`（docpaths 数组）；内部 `/api/system/remove-document(s)` | 已落地（06），并同步清除宿主指纹 | 适配：先删向量再删文件，需确认返回 | 06 |
| 文档固定 | 工作区文档 `pinned`（`workspaces.js` 更新逻辑） | 已落地（06）：徽标 + `update-pin` | 直接 | 06 |
| 解析文件管理 | `GET /workspace/:slug/parsed-files`、`POST /parse`、`/move-parsed-files`、`DELETE /delete-parsed-files` | 未接（06 未使用；与文档库视图重叠，留到 07 按需） | 适配 | 06/07 |
| 嵌入到工作区 | `POST /api/v1/workspace/:slug/update-embeddings` | 无 | 直接（这是唯一真正入库的调用） | 07 |
| 解析即嵌入 | `POST /workspace/:slug/upload-and-embed` | 无 | 直接 | 07 |
| 移除并反嵌入 | `DELETE /workspace/:slug/remove-and-unembed` | 无 | 直接 | 07 |
| 重置向量库 | `DELETE /workspace/:slug/reset-vector-db` | 无 | 直接 + 危险确认 | 07 |
| 嵌入进度/队列 | `GET /workspace/:slug/embed-progress`、`DELETE /embed-queue` | 无 | 适配：进度是轮询不是推送 | 07 |
| 接受的文件类型 | `GET /api/v1/document/accepted-file-types` | 已落地（06）：扩展名白名单由此推导，不硬编码 | 直接（文件选择器过滤） | 06 |
| 元数据 schema | `GET /api/v1/document/metadata-schema` | 已接线（06），界面暂未用 | 直接（可延后） | 06 |

## C. 嵌入与向量

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| 嵌入引擎选择 | `server/utils/EmbeddingEngines/` 14 个 | 无 | 适配：由 OrbytideUI 设置页统一写入 | 07/09 |
| 向量库选择 | 10 个 provider（`base.js` 不算），默认 lancedb | 无 | 直接：桌面只暴露 lancedb + 可选 pgvector | 07 |
| 分块参数 | `TextSplitter`（chunk size/overlap） | 无 | 适配：写入 env 后需重启 | 07 |
| 向量计数校验 | `GET /api/v1/system/vector-count` | 无 | 直接（每次嵌入后断言增长） | 07 |
| 单工作区检索 | `POST /api/v1/workspace/:slug/vector-search` | 已落地（06）：按真实 `results[].metadata` 映射；P-009 后无云 Key 也能检索 | 适配：返回 `Citation[]`（04 完成 DTO，08 接线到聊天引用） | 04/06/08 |
| 跨工作区检索 | `POST /api/workspace/search` | 无 | 适配（内部端点，需 session 或改公共路径） | 08 |
| 文档重排（rerank） | 仅 `aibitat/utils/toolReranker.js`（工具选择，非文档） | 无 | 暂缺：不自建；靠相似度阈值 + topN 控制 | 08 |
| 相似度阈值 | 工作区设置 `similarityThreshold` | 无 | 直接 | 08 |

## D. 对话与引用

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| RAG 非流式对话 | `POST /api/v1/workspace/:slug/chat` | 无 | 直接（仅测试/回退用） | 08 |
| RAG 流式对话 | `POST /api/v1/workspace/:slug/stream-chat`（SSE） | 无 | 适配：SSE → `chat.delta` 翻译 | 08 |
| 线程流式对话 | `POST /api/v1/workspace/:slug/thread/:threadSlug/stream-chat` | 无 | 适配 | 10 |
| OpenAI 兼容入口 | `POST /api/v1/openai/chat/completions` 等 5 条 | 无 | 不适用（自有 ChatPipeline） | — |
| 附件 | `stream.js` 的 `attachments`（文件/图片） | 无 | 适配：先上传再引用 docpath | 08 |
| 来源引用 | `apiChatHandler.js` `sources`、`stream.js` 逐条 push | 无 | 适配：映射 `Citation[]`，可点击回原文 | 08 |
| 语音合成 | `GET /workspace/:slug/tts/:chatId` | 无 | 不适用（桌面可用系统 TTS） | — |
| 语音转写 | `POST /api/system/transcribe-audio`（whisper） | 无 | 直接（可选，默认关闭） | 18 |
| 消息反馈 | `POST /workspace/:slug/chat-feedback/:chatId` | 无 | 直接（可延后） | 15 |
| 提示历史 | `GET/DELETE /workspace/:slug/prompt-history` | 无 | 直接 | 10 |

## E. 线程与会话

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| 线程创建/列表 | `POST /thread/new`、`GET /workspace/:slug/threads` | 无 | 适配：仅当用户选"Anything Agent 会话"才建线程 | 10 |
| 线程改名/删除/批量删 | `POST /thread/:threadSlug/update`、`DELETE`、`DELETE /thread-bulk-delete` | 无 | 适配 | 10 |
| 线程消息 | `GET /thread/:threadSlug/chats`、`update-chat`、`delete-edited-chats` | 无 | 适配 | 10 |
| 线程分支 | `POST /workspace/:slug/thread/fork` | 无 | 不适用 | — |
| 会话导出 | `GET /api/v1/system/export-chats`、`POST /export-chat/:type` | 无 | 直接（导出 md/json） | 16 |
| 会话删除 | `POST/DELETE /system/workspace-chats` | 无 | 适配 | 16 |

## F. Agent / MCP / Flows / 自动化

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| Agent 技能集 | `server/utils/agents/aibitat/plugins/`：filesystem、create-files、web-browsing、web-scraping、sql-agent、gmail、google-calendar、outlook、memory、generate-image、rechart、summarize、request-user-input、router-classifier、chat-history、file-history、cli、websocket、http-socket 等 21 个 | 无 | 适配：白名单只开桌面可用项（filesystem/create-files/web/mcp/sql） | 11 |
| 技能可用性探测 | `GET /api/agent-skills/*/is-available` | 无 | 直接 | 11 |
| 技能白名单 | `POST /api/agent-skills/whitelist/add` | 无 | 直接（默认全关，用户逐项开） | 11 |
| Agent 实时通道 | WS `/api/agent-invocation/:uuid`（express-ws） | 无 | 适配：WS → IPC 事件桥 | 11 |
| Agent 产物（文件/图片） | `GET /agent-skills/generated-files/:filename`、`/image-generation/generated-images/:filename`、`/api/v1/document/generated-files/:filename` | 无 | 直接（写入会话 workspace 后打开） | 11/14 |
| MCP 服务管理 | `/api/v1/mcp-servers` 7 条 + 内部 `/api/mcp-servers/*` toggle | 无 | 直接（默认关闭，需用户显式启用） | 11 |
| Agent Flows CRUD | `/api/agent-flows/save`、`list`、`:uuid`、`toggle` | 无 | 适配 | 12 |
| Agent Flows 执行 | `POST /agent-flows/:uuid/run` **在上游被注释掉**（`agentFlows.js:105`），仅定时任务与内部执行器可跑 | 无 | 暂缺：需补丁开放或经 scheduled-job 间接触发 | 12 |
| 记忆 | `GET/POST /workspaces/:slug/memories`、`PUT/DELETE /memories/:id`、`promote`、`demote` | 无 | 直接 | 12 |
| 定时任务 | `/api/scheduled-jobs` 11 条（CRUD/toggle/trigger/runs） | 无 | 适配：默认关闭，需显式开启 | 12 |
| Slash 命令预设 | `/api/system/slash-command-presets` 4 条 | 无 | 直接（映射自有命令面板） | 12 |
| Prompt 变量 | `/api/system/prompt-variables` 4 条 | 无 | 直接 | 12 |
| 模型路由 | `/api/model-routers` 9 条 | 无 | 直接（延后，先单模型） | 12 |

## G. 系统 / 安全 / 运维

| 能力 | 上游证据 | 现状 | 决策 | 阶段 |
|---|---|---|---|---|
| 首次初始化 | `GET/POST /api/onboarding`、`GET /api/setup-complete` | 有（`AnythingEngine.EnsureInitialisedAsync` 自动代跑） | 适配：宿主代跑，用户看不到 | 完成 @03 |
| API Key 自助生成 | `/api/system/api-keys` 3 条 | 有（`seed-bootstrap.mjs` 建 Key，AES-GCM+DPAPI 保护） | 改为宿主生成并加密保存 | 完成 @03 |
| 环境配置写入 | `POST /api/system/update-env`、`GET /env-dump` | 无 | 适配：仅宿主调用，白名单字段 | 09 |
| 系统设置读取 | `GET /api/v1/system` | 有（`ServerBaseUrl` 健康检查用） | 直接（健康/版本/向量库） | 完成 @03 |
| 事件日志 | `/api/system/event-logs` | 无 | 直接（排查用，默认关） | 17 |
| 指标 | `GET /api/utils/metrics` | 无 | 直接 | 18 |
| 多用户/角色/邀请 | `admin.js`、`invite.js`、`multiUserProtected.js` | 无 | 不适用（单用户） | — |
| Embed 小组件 | `/api/v1/embed*` 6 条、`embedManagement.js` 6 条 | 无 | 不适用（无对外站点） | — |
| 社区 Hub | `/api/community-hub/*` 8 条 | 无 | 不适用（外部内容分发） | — |
| Telegram | `/api/telegram/*` 10 条 | 无 | 不适用 | — |
| 浏览器扩展 | `/api/browser-extension/*` 17 条 | 无 | 不适用 | — |
| Web Push | `/api/web-push/*` 2 条 | 无 | 不适用 | — |
| 主题色板 | `GET /api/system/theme-palettes` | 无 | 不适用（自有设计系统） | — |
| 服务绑定 | `app.listen(port)` 未指定 host（`utils/boot/index.js:68`） | 只监听 `127.0.0.1`（P-001 已接线，`SERVER_HOST`/`COLLECTOR_HOST=127.0.0.1`） | 已修复：只绑环回 | 完成 @03 |
| 遥测 | `setupTelemetry()`（`boot/index.js:72`） | 已设 `DISABLE_TELEMETRY=true`（未抓包验证） | 风险：默认关闭并验证 | 完成 @03（抓包留 17） |
| 静态前端托管 | `NODE_ENV!=="development"` 时托管 `server/public` 并回退 `MetaGenerator` | `HEADLESS=true` 下 `GET /` 404（P-002 已接线） | 风险：headless 模式跳过 + 永不导航 | 完成 @03 |
| 调试路由 | `NODE_ENV=development` 打开 `/api/v/:command` | 未启用（引擎固定 `NODE_ENV=production`） | 风险：生产永不开 development | 完成 @03 |

## 09 交付状态（2026-12-06）

| 项 | 实测结果 | 状态 |
|---|---|---|
| 窗口关闭 | `OnClosing` 取消生成 → 停工作区 → 停引擎 → 释放 WebView2 → 2.5 秒预算；`CloseMainWindow` 到退出 **0.2 s** | 已落地（真实点击待复看） |
| 启动顺序 | 聊天页在助理核心就绪后立即导航；代码工作区后台预热，20 秒未起则隐藏并记 `ide.state` | 已落地 |
| 轨迹落盘 | `sessions/<folder>/session.v4.jsonl`（移植 DeepSeek Harness 的会话日志格式：头行、事件信封、`seq` 连号、`surfaceOp`、`ignorable`）；追加是唯一写操作；`TrajectoryProbe` 53 项 | 已落地 |
| 计时流 | `assistant/message.stream` 存压缩增量串（`time0`/`dt[]`/`texts[]`），首字延迟与增量数从磁盘记录算，不是界面估算；轨迹页显示「首字 N ms · N 增量」 | 已落地 |
| 聊天记录来源 | `chat.transcript` 由会话日志推导（`SessionChat`），气泡、工具 chip、首字延迟与轨迹页读同一串事件；`chat.json` 仅存请求装配用的 turns | 已落地（`WebProbe [20]` 7 项） |
| surface 推导 | `append`/`replace` + `sourceEventSeqs` 覆盖校验；压缩替换可正确遮蔽被吸收的消息（写入路径尚无） | 已落地 |
| 会话日志迁移链 v0–v3 | 未移植；读到非 v4 明确拒绝，不猜 | **有意不做** |
| 轨迹内容 | 系统提示词 / 用户原文 / 附件 / 每条检索片段 / 每轮助手文字（final 标记）/ 每次工具调用（参数、输出、耗时、成功） / 取消与失败原因 | 已落地 |
| 轨迹页面 | 轮次分组 + 步骤行（含首字延迟与增量数）+ 统计条 + 搜索 + 清空；进入页面先 `trajectory.get`；步骤被展示设置过滤时明说原因；`WebProbe [18]` 断言 | 已落地（真实渲染待复看） |
| 通用设置 | 主题（浅/深/跟随系统）、字号、步骤展示、收起时机、收起后显示的回复、繁忙时发送、版本；`settings.state` 到达后按当前分页重建 | 已落地 |
| 知识库可用性 | 文件夹卡片（含 0 篇"空文件夹"）、向量模型来源与权重路径、分场景空态 | 已落地 |
| 开发者模式 | 唯一证据闸门：速率/ttft/首字延迟、token、模型地址与接口、检索相关度、注入字符、会话下方账单摘要、代理页、数据位置、运行诊断；关着时全部不出现 | 已落地（`WebProbe [18]` 13 项） |
| 生成中交互 | 无浮动接收卡；发送键变方形停止键 + Esc；排队消息以一行可见（立即发送/编辑/取消） | 已落地（`WebProbe [17]`） |
| 语言 / 更新渠道 | 仅中文、无更新器 | **有意不做**（做出来是假开关） |
| dsh 模式的普通对话 | 不提供：dsh 无逐 token 流，接上等于取消流式 | **有意不做**（ADR-0019） |
| DeepSeek Harness 接缝 | `dsh --profile headless --json` 子进程；NDJSON → `chat.delta/thinking/usage/done`；`--session-id` 按对话目录落盘；取消杀整树；并发第二个被拒；`DshEngineProbe` 37 项（含真运行时用例） | 已落地（ADR-0019） |
| 任务引擎设置 | 「Agent 与搜索模式」：原生流式 / DeepSeek Harness；运行时可用性、Node 版本、路由文件、缺失原因都在页面上；`WebProbe [19]` 8 项 | 已落地 |
| DeepSeek Harness 源码级 fork | 运行时用 npm 同版本构建产物（1.4 GB，Node ≥ 24.9 无法随包分发）；vendor 424 包子集与 Windows `pnpm build` **未做**；自有补丁 0 文件 0 行 | **未做**（路径见 `DSH_ENGINE.md` 第六节） |

## 追踪规则

1. 每行实现后把"阶段"改为"完成 @<提交哈希>"，并在 `EXECUTION_LOG.md` 留证据。
2. 新增能力（上游 1.21+）先补本表再写代码。
3. "不适用"必须写理由，不允许留空。
4. 任何"暂缺"在 `API_MAP.md` 的补丁清单有对应条目。
