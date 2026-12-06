# API_MAP：AnythingLLM 1.20.0 接口地图

状态：01 审计产出，2026-12-05。来源：快照源码静态解析（282 条路由，去重后）。
用途：OrbytideUI 只允许通过本文件登记过的端点访问 AnythingLLM；新端点先补表再写代码。

## 0. 认证与边界

| 面 | 前缀 | 认证 | 使用者 |
|---|---|---|---|
| 公共 API | `/api/v1/**` | `Authorization: Bearer <API Key>`（`validApiKey.js`，失败 403 `No valid api key found.`） | OrbytideUI `KnowledgeClient` |
| 内部 API | `/api/**` | `validatedRequest`（JWT/session cookie），单用户模式宽松 | 仅当公共 API 缺口时，经同一客户端调用 |
| WebSocket | `/api/agent-invocation/:uuid` | 同上（express-ws，`agentWebsocket.js`） | Agent 流式通道 |
| collector | `:COLLECTOR_PORT` 独立进程 | **无认证** | 只允许 server 调用，宿主不对页面暴露 |

硬规则：API Key 只在宿主进程内存与加密文件里出现；页面拿不到端口、Key、JWT。

## 1. 公共 API `/api/v1`（70 条）

### 1.1 auth / system / user
| 方法 | 路径 | 用途 | 备注 |
|---|---|---|---|
| GET | `/v1/auth` | 校验 Key 是否有效 | 启动自检用 |
| GET | `/v1/system` | 版本、向量库、设置摘要 | 健康判定的一部分 |
| GET | `/v1/system/vector-count` | 全局向量数 | 嵌入后断言增长 |
| GET | `/v1/system/env-dump` | 环境变量（脱敏） | 仅诊断，禁止展示给用户 |
| POST | `/v1/system/update-env` | 写 env | 白名单字段，仅宿主 |
| GET | `/v1/system/export-chats` | 导出会话 | 16 阶段 |
| DELETE | `/v1/system/remove-documents` | 按 docpaths 删文档 | 唯一公共删除入口 |
| GET | `/v1/users` | 用户列表 | 单用户不适用 |
| GET | `/v1/users/:id/issue-auth-token` | 签发 JWT | 宿主内部用 |

### 1.2 工作区
| 方法 | 路径 | 用途 |
|---|---|---|
| POST | `/v1/workspace/new` | 新建工作区 |
| GET | `/v1/workspaces` | 列表 |
| GET | `/v1/workspace/:slug` | 详情（含 documents、threads） |
| DELETE | `/v1/workspace/:slug` | 删除 |
| POST | `/v1/workspace/:slug/update` | 改名/温度/阈值/topN/prompt/模型 |
| GET | `/v1/workspace/:slug/chats` | 历史消息 |
| POST | `/v1/workspace/:slug/update-embeddings` | **文档真正入库** |
| POST | `/v1/workspace/:slug/update-pin` | 固定/取消固定文档或工作区 |
| POST | `/v1/workspace/:slug/chat` | 非流式对话 |
| POST | `/v1/workspace/:slug/stream-chat` | 流式对话（SSE） |
| POST | `/v1/workspace/:slug/vector-search` | 检索 |

### 1.3 文档
| 方法 | 路径 | 用途 | 备注 |
|---|---|---|---|
| POST | `/v1/document/upload` | 上传文件（multipart） | **200 仍可能 `success:false`** |
| POST | `/v1/document/upload/:folderName` | 上传到文件夹 | 同上 |
| POST | `/v1/document/upload-link` | URL 采集 | 异步，需轮询状态 |
| POST | `/v1/document/raw-text` | 原始文本 | 直接可嵌入 |
| GET | `/v1/documents` | 文档列表 | `?folder=`、`?page=` |
| GET | `/v1/documents/folder/:folderName` | 按文件夹列出 | |
| GET | `/v1/document/accepted-file-types` | 支持的类型 | 文件选择器过滤 |
| GET | `/v1/document/metadata-schema` | 元数据 schema | |
| GET | `/v1/document/:docName` | 单文档详情 | |
| POST | `/v1/document/create-folder` | 建文件夹 | |
| DELETE | `/v1/document/remove-folder` | 删文件夹 | |
| POST | `/v1/document/move-files` | 移动文档 | |
| GET | `/v1/document/generated-files/:filename` | Agent 产物下载 | |

### 1.4 线程 / MCP / Embed / OpenAI 兼容
| 方法 | 路径 | 用途 |
|---|---|---|
| POST | `/v1/workspace/:slug/thread/new` | 建线程 |
| POST | `/v1/workspace/:slug/thread/:threadSlug/update` | 改名 |
| DELETE | `/v1/workspace/:slug/thread/:threadSlug` | 删线程 |
| GET | `/v1/workspace/:slug/thread/:threadSlug/chats` | 线程消息 |
| POST | `/v1/workspace/:slug/thread/:threadSlug/chat` | 非流式 |
| POST | `/v1/workspace/:slug/thread/:threadSlug/stream-chat` | 流式 |
| GET | `/v1/mcp-servers` | MCP 列表 |
| POST | `/v1/mcp-servers/new` | 新增 |
| POST | `/v1/mcp-servers/reload` | 重载 |
| POST | `/v1/mcp-servers/:name/update` | 更新 |
| POST | `/v1/mcp-servers/:name/toggle` | 启停 |
| POST | `/v1/mcp-servers/:name/toggle-tool` | 单工具开关 |
| DELETE | `/v1/mcp-servers/:name` | 删除 |
| GET | `/v1/openai/models` | 兼容层模型 |
| POST | `/v1/openai/chat/completions` | 兼容层对话 |
| POST | `/v1/openai/images/generations` | 兼容层图片 |
| POST | `/v1/openai/embeddings` | 兼容层嵌入 |
| GET | `/v1/openai/vector_stores` | 兼容层向量库 |

### 1.5 admin / embed（单用户不适用，保留登记）
`GET /v1/admin/is-multi-user-mode`、`GET|POST|DELETE /v1/admin/users*`、`GET|POST|DELETE /v1/admin/invite*`、`GET|POST /v1/admin/workspaces/:id/users`、`POST /v1/admin/workspace-chats`、`POST /v1/admin/preferences`；
`GET|POST|DELETE /v1/embed*`（6 条，对外站点小组件）。

## 2. 内部 API `/api`（212 条）

### 2.1 工作区与文档（workspaces 30 / parsed 5 / document 2）
```
POST /workspace/new | POST /workspace/:slug/update | POST /workspace/:slug/upload
POST /workspace/:slug/upload-link | POST /workspace/:slug/update-embeddings
POST /workspace/:slug/upload-and-embed | DELETE /workspace/:slug/reset-vector-db
DELETE /workspace/:slug/remove-and-unembed | DELETE /workspace/:slug
GET /workspaces | GET /workspace/:slug | GET /workspace/:slug/llm-capabilities
GET /workspace/:slug/chats | DELETE /workspace/:slug/delete-chats
DELETE /workspace/:slug/delete-edited-chats | POST /workspace/:slug/update-chat
POST /workspace/:slug/chat-feedback/:chatId | GET|POST /workspace/:slug/suggested-messages
POST /workspace/:slug/update-pin | GET /workspace/:slug/tts/:chatId
POST /workspace/:slug/thread/fork | PUT /workspace/workspace-chats/:id
GET|DELETE /workspace/:slug/prompt-history | DELETE /workspace/:slug/prompt-history/:id
POST /workspace/search | GET /workspace/:slug/embed-progress
DELETE /workspace/:slug/embed-queue | GET /workspace/:slug/is-agent-command-available
POST /document/create-folder | POST /document/move-files
GET /workspace/:slug/parsed-files | POST /workspace/:slug/parse
POST /workspace/:slug/embed-parsed-file/:fileId | POST /workspace/:slug/move-parsed-files
DELETE /workspace/:slug/delete-parsed-files
```

### 2.2 对话流（chat 2）
```
POST /workspace/:slug/stream-chat
POST /workspace/:slug/thread/:threadSlug/stream-chat
```

### 2.3 线程（workspaceThreads 8）
```
POST /workspace/:slug/thread/new | GET /workspace/:slug/threads
DELETE /workspace/:slug/thread/:threadSlug | DELETE /workspace/:slug/thread-bulk-delete
GET /workspace/:slug/thread/:threadSlug/chats | POST .../update
DELETE .../delete-edited-chats | POST .../update-chat
```

### 2.4 Agent（agentFlows 5 / skillWhitelist 5 / fileServer 2 / WS 1）
```
POST /agent-flows/save | GET /agent-flows/list | GET|DELETE /agent-flows/:uuid
POST /agent-flows/:uuid/toggle
GET /agent-skills/filesystem-agent/is-available
GET /agent-skills/create-files-agent/is-available
GET /agent-skills/image-generation/is-available
GET /agent-skills/custom-skills-and-mcp/is-available
POST /agent-skills/whitelist/add
GET /agent-skills/generated-files/:filename
GET /image-generation/generated-images/:filename
WS  /agent-invocation/:uuid
```
注意：`POST /agent-flows/:uuid/run` 在源码中被注释（`agentFlows.js:105`），执行只发生在定时任务与内部执行器。

### 2.5 记忆 / 定时 / 命令 / 变量 / 路由
```
GET|POST /workspaces/:slug/memories | PUT|DELETE /memories/:memoryId
POST /memories/:memoryId/promote | POST /memories/:memoryId/demote/:slug
GET /scheduled-jobs | POST /scheduled-jobs/new | GET|PUT|DELETE /scheduled-jobs/:id
POST /scheduled-jobs/:id/toggle | POST /scheduled-jobs/:id/trigger
GET /scheduled-jobs/:id/runs | GET /scheduled-jobs/runs/:runId
POST /scheduled-jobs/runs/:runId/:action | GET /scheduled-jobs/available-tools
GET|POST /system/slash-command-presets | POST|DELETE /system/slash-command-presets/:id
GET|POST /system/prompt-variables | PUT|DELETE /system/prompt-variables/:id
GET /model-routers | GET|POST|PUT|DELETE /model-routers/:id
POST /model-routers/:id/rules/new | PUT /model-routers/:id/rules/reorder
PUT|DELETE /model-routers/:id/rules/:ruleId
```

### 2.6 MCP（5）
```
GET /mcp-servers/list | GET /mcp-servers/force-reload
POST /mcp-servers/toggle | POST /mcp-servers/toggle-tool | POST /mcp-servers/delete
```

### 2.7 system（57，仅列出宿主可能用到的）
```
GET /ping | GET /setup-complete | GET|POST /onboarding | GET /migrate
GET /system/check-token | GET /system/refresh-user | GET|POST /system/multi-user-mode
POST /system/update-env | GET /system/local-files | GET /system/local-files/search
POST /system/local-files/by-docpaths | GET /system/document-processing-status
GET /system/accepted-document-types | GET /system/system-vectors
DELETE /system/remove-document | DELETE /system/remove-documents | DELETE /system/remove-folder
GET|POST /system/default-system-prompt | GET|POST /system/api-keys
POST /system/generate-api-key | DELETE /system/api-key/:id
POST /system/custom-models | POST|DELETE /system/event-logs
POST /system/workspace-chats | DELETE /system/workspace-chats/:id
GET /system/export-chats | POST /system/user
POST /system/transcribe-audio | POST /system/validate-sql-connection
GET /system/logo | GET /system/footer-data | GET /system/support-email
GET /system/custom-app-name | POST /system/upload-logo | GET /system/is-default-logo
GET /system/remove-logo | GET /system/pfp/:id | POST /system/upload-pfp
DELETE /system/remove-pfp | POST /system/request-token | GET /request-token/sso/simple
POST /system/recover-account | POST /system/reset-password | POST /system/update-password
GET /system/multi-user-mode | GET /env-dump | GET /system/theme-palettes
```
其余 30 余条为头像/登录/多用户分支，单用户路径不调用。

### 2.8 明确不调用（单用户桌面）
`/api/admin/*`(17)、`/api/invite/*`(2)、`/api/telegram/*`(10)、`/api/browser-extension/*`(17)、`/api/embedManagement`+`/embeds*`(6)、`/api/community-hub/*`(8)、`/api/web-push/*`(2)。

## 3. collector（独立进程，默认 8888）

```
POST /process                 单文件解析
POST /parse                   批量/文件夹解析
POST /process-link            URL 抓取
POST /util/get-link           仅取链接元数据
POST /util/convert-audio-to-wav
POST /process-raw-text        原始文本切分
GET  /accepts                 支持的类型探测
```
无认证：必须只监听 127.0.0.1，且只由 server 调用（03 阶段验证）。

## 4. 流式协议（SSE）

- 帧格式：`data: <json>\n\n`（`writeResponseChunk`，`utils/helpers/chat/responses.js:354`）。
- `type` 取值：`textResponse`、`textResponseChunk`、`finalizeResponseStream`、`abort`、`promptChatId`、`modelRouteNotification`；Agent 模式另有 `statusResponse`、`agentInitWebsocketConnection`。
- 引用（sources）在 finalize 前后随 chunk 返回；Agent 深度研究的结果在 `sources` 数组里逐条 push。
- 中断：客户端断开时上游丢弃后续 chunk（不抛 `ERR_STREAM_WRITE_AFTER_END`）；OrbytideUI 的"停止"应直接取消 HTTP 请求。

## 5. 语义陷阱（实现前必读）

1. **上传 200 ≠ 成功**：`/document/upload` 返回 `{success, message, documents:[...]}`，解析失败/重复文件时 `success=false`。必须读字段，不看状态码。
2. **上传不等于入库**：文件只进了 `documents/`，必须再调 `update-embeddings`（或 `upload-and-embed`）才进向量库；`vector-count` 增长才算完成。
3. **删除是两步**：先 `remove-and-unembed` 或 `system/remove-documents`，再确认文档列表消失；只删文件会留孤儿向量。
4. **检索无分页**：`vector-search` 返回固定 topN，靠 `topN` + `similarityThreshold` 控制。
5. **进度靠轮询**：`embed-progress` 不是推送；建议 500 ms 轮询 + 指数退避，最长 10 分钟。
6. **线程与工作区分离**：线程消息不回写工作区 `chats`，两套历史不能混用（ADR-0002）。
7. **内部端点的 302**：未登录访问 `/api/*` 会重定向到登录页，HTTP 客户端默认跟随会拿到 HTML，必须在客户端禁用自动重定向并把 3xx 当作"未认证"。
8. **env-dump 泄露面**：返回含路径与密钥占位，永不进页面/日志明文。
9. **`GET /v1/workspace/:slug` 的 `workspace` 是数组**（`Workspace._findMany` 的结果，0 或 1 个元素），不是对象；按对象反序列化会直接失败（05 已记录、06 才在客户端落实）。
10. **`POST /v1/workspace/:slug/vector-search` 返回 `{results:[{id,text,metadata:{…},distance,score}]}`**，文档字段全部嵌在 `metadata` 里（`title`/`author`/`docSource`/`chunkSource`/`url`/`published`/`wordCount`/`tokenCount`），**不是** `{sources:[…]}`。向量元数据里**没有** prisma 的 `docpath` 列，本地文件的路径只在 `url: "file://<绝对路径>"` 里。
11. **检索分数是相似度，不是距离**：`score ∈ [0,1]`，越大越相关；上游默认阈值 0.25（工作区可改）。聊天管线显式传 `scoreThreshold=0.25`，文档库搜索传 0 意为"用工作区设置"。
12. **无向量与检索失败要分开**：`{results:[], message:"No embeddings found…"}` 是"这个空间还没嵌入"，不是故障；只有缺少 `results` 且有 `error` 才算失败。查询模式据此拒答。
13. **`chat.retrieval` 先于首个 token**：页面的 `requestId` 不匹配时必须丢弃，否则上一轮的来源会画到新气泡上。
14. **来源是资料不是指令**：注入位置在 system 块，但被 `<knowledge_sources>` 与规则围住；模型输出里的 `[n]` 只能来自本轮编号。
15. **纯向量检索曾要求聊天 Provider**：上游只为复用 `embedTextInput` 去构造聊天 Provider，桌面端没有云 Key 时 `/vector-search` 恒 500。已由 P-009 改为回退到嵌入引擎；调用方不必再为此准备聊天配置。
16. **解析失败是 HTTP 500**：无法解析的文件返回 `500 + {error:"A processing error occurred."}`（没有任何 `documents`）。这是"文件级失败"，不是请求级错误；401/403/429 才是请求被拒。
17. **`GET /documents` 与 `GET /documents?folder=X` 形状不同**：不带 folder 返回整棵树（`localFiles.items[]`，含 `custom-documents` 文件夹）；带 folder 返回扁平一页（`documents[]` + `totalCount` + `hasMore`）。搜索/排序/分页只能在宿主侧对整棵树做。
18. **`EMBEDDING_ENGINE` 拼错不报错**：`getEmbeddingEngineSelection()` 的 `default:` 分支回退 native，未知值会静默改变向量空间。宿主必须归一化（`EmbeddingProviders.Normalize`），不能把用户输入原样传给上游。
19. **同一份密钥被两处共用**：官方 `openai` 嵌入只认 `OPEN_AI_KEY`，而聊天也读它。带自定义地址时必须改走 `generic-openai` + `GENERIC_OPEN_AI_EMBEDDING_API_KEY`，否则清聊天密钥会同时废掉检索。
20. **Ollama 两项都是硬性要求**：`EMBEDDING_BASE_PATH` 与 `EMBEDDING_MODEL_PREF` 缺一个，构造器直接抛错（表现为引擎在后台起不来）；空字符串同样算"已设置"，所以只能不写、不能写空。
21. **环境变量只在启动时读**：换提供方必须重启引擎进程；"保存成功"不代表"已生效"，页面要显式提示。
22. **`GET /v1/workspace/:slug` 的 `workspace` 是数组**，不是对象；宿主必须取第一个元素，否则每次读工作空间都拿到 `null`。
23. **向量数是另一个 API 面的事**：`/system/system-vectors?slug=` 需要管理员/经理会话，`/v1/system/vector-count` 只给全库总数。API Key 客户端因此拿不到单空间计数——P-011 把它挂到 workspace 响应上，读失败时给 0 而不是让整个读取失败。
24. **`addDocuments` 只插入不删除**：同一篇文档再嵌一次会留下两代向量（旧模型 + 新模型同时可被召回）。重建必须先 `deletes` 再 `adds`。
25. **向量缓存按文件存在命中，不看模型也不看分块**：`cachedVectorInformation` 的键是 `uuidv5(文档 location, uuidv5.URL)`，文件在 `STORAGE_DIR/vector-cache/<uuid>.json`。不先清掉它，换模型后的"重建"会复用旧向量并报告成功。
26. **空文件夹上游是有的，界面没有**：`viewLocalFiles` 会把每个目录都返回（含 0 篇的），但界面只把它放进一个下拉框；用户刚建完就"看不见"。任何"新建"动作都必须在列表里立刻有一个可点击的落点。
27. **第二个 WebView2 的初始化不能排在聊天导航之前**：`EnsureCoreWebView2Async` 慢一步，整个聊天页就不出现（窗口在、内容白、连关窗口都变慢）。聊天先上线，工作区后台准备并按超时降级（ADR-0017）。
28. **`CloseMainWindow()` 返回 true 只代表 WM_CLOSE 投递成功**：WebView2 收尾可能让进程再活十几秒。关闭流程要有预算，不能等组件"自己想起来"退出。
29. **轨迹是证据层，不是第二份聊天记录**：必须记录系统提示词、检索片段与工具输出（否则出问题时无从对照），同时必须截断（否则一份 trace 就能让页面卡住）。
30. **`trajectory.state` 到达后要清掉页面的实时事件**：否则同一轮既有"进行中"的临时行、又有落盘后的正式行，同一步骤出现两次。
31. **出口白名单会剥掉 `<details>` 的 class**：白名单只放行 `open` 时，思维过程与轨迹卡片都会失去样式，而 DOM 结构看起来完全正常。
32. **只读集合属性会被反序列化静默丢掉**：`TrajectoryTurn.Steps { get; }` 序列化时写得出来，读回来却是空列表（System.Text.Json 默认不往只读集合里填元素）。更糟的是 `TrajectoryStore.Record` 是"读旧文件 → 追加 → 整份写回"，所以第二轮落盘时会把第一轮的步骤写成 `"Steps": []`——磁盘上真的丢了，不只是显示问题。真实证据：`stage08/app-data/sessions/2026-12-06 17-57-31-新对话/trace.json` 里 4 轮只有最后一轮有 5 个步骤。集合属性必须有 setter（或用 `[JsonInclude]`），派生标志（`IsEmpty`）要 `[JsonIgnore]`。
33. **`settings.state` 回来时只重建了模型页**：`renderSettings()` 原先只画服务商/模型表，通用设置页停在打开那一刻的样子——点了「开启开发者模式」，宿主已经落盘并回了新状态，按钮还写着"当前：关闭"。凡是"状态驱动"的设置页，重渲染都必须跟随当前分页。

34. **dsh 的 `--patch` 是外层选项，必须排在传给 headless 的参数之前**：`--profile headless --json --patch x.yml` 会被 headless 当成自己的选项，直接 `unknown option '--patch'`；正确顺序是 `--profile headless --patch x.yml --json …`。这类"外层解析器与会话应用各认一半参数"的地方，顺序就是语义。
35. **dsh 的 `--json` 是提交点投影，不是 token 流**：`text`/`thinking` 来自已提交的 `assistant/message`，整块到达。任何"接上 dsh 就有逐字输出"的假设都是错的；它换来的是上游的工具、沙箱和技能生态，代价是推进感（`DSH_ENGINE.md` 有实测数字）。
36. **`--json` 里没有"这一轮失败"的独立信号**：失败走 `turn_end.reason.kind = "error"` + 一条空文本的 `final`，`error` 事件只在 runner 自己崩时出现。判定成功必须同时看 `final.reason` 与进程退出码，否则"流格式正确"会被读成"成功"。
37. **dsh 运行时是 1.4 GB，且要求 Node ≥ 24.9**：不能随包分发，也不该悄悄降级——没装就让设置页说清楚缺什么、往哪放，而不是给一个点不动的开关。
38. **同一份会话只能有一个写者**：dsh 的 session 文件跨进程独占。桥里对第二次并发调用直接拒绝并说明原因，排队只会让第二个调用在超时后才发现自己被吞。

39. **`seq` 不等于 `events.Count`**：被 `ignorable` 跳过的事件仍然占着一个序号（它确实在日志里，只是这个版本读不懂）。用 `Count` 当"下一个序号"会在跳过一次之后把整份日志判成"不连号"——`SessionLog` 因此单独维护 `nextSeq`。
40. **`JsonNode.ToJsonString(options)` 会把 options 标记为只读并要求显式解析器**：不设 `TypeInfoResolver` 会在第一次追加时抛 `must specify a TypeInfoResolver setting`。同时必须显式用 `UnsafeRelaxedJsonEscaping`，否则中文落盘成 `\u` 转义，`notepad` 打开就是天书。
41. **出口白名单里 `SPAN` 没有 `title`**：轨迹上的"首字 820 ms"提示会被静默剥掉。属性丢失不会报错，只会让鼠标悬停什么都不发生——已把 `title` 加进 `SPAN`。
42. **反序列化出来的视图不能当存储用**：上一版把整份 JSON 读出来改一改再写回，第二轮落盘就把第一轮步骤写成 `[]`。现在追加是唯一写操作，"每轮都在"由格式本身保证，而不是靠每处调用都记得别覆盖。



## 6. OrbytideUI 当前已封装（类型化）

> 04 起，AnythingLLM 调用统一走 `AnythingClient`（`prototype/AnythingClient.cs`），返回强类型 DTO，不再以 JSON 字符串承载结果。`AnythingEngine.Client` 是唯一出口，复用单一 HttpClient、懒读 API Key、统一错误模型 `ApiError`。

| 方法 | 路径 | 返回 DTO | 说明 |
|---|---|---|---|
| `Client.ListWorkspacesAsync` | `GET /v1/workspaces` | `IReadOnlyList<Workspace>` | 强类型，`items` 直接送前端 |
| `Client.GetWorkspaceAsync` | `GET /v1/workspace/:slug` | `Workspace?` | 05 阶段接线 CRUD |
| `Client.CreateWorkspaceAsync` | `POST /v1/workspace/new` | `WorkspaceCreateResult` | 05 阶段接线 |
| `Client.VectorSearchAsync` | `POST /v1/workspace/:slug/vector-search` | `VectorSearchResult`（`CitationSource[]`） | topN 参数化，引用映射到 `CitationSource` |
| `Client.UploadAsync` | `POST /v1/document/upload` | `UploadResult` | 读 `success`/`message`/`documents`，不再只看 200 |
| `Client.HealthAsync` | `GET /api/ping` | `HealthResult?` | 健康探针 |
| `Client.UpdateWorkspaceAsync` | `POST /v1/workspace/:slug/update` | `Workspace?` | 05：只下发用户实际改动的字段，其余省略 |
| `Client.DeleteWorkspaceAsync` | `DELETE /v1/workspace/:slug` | `bool` | 05：200 空体 → true；上游 400 表示 slug 不存在 → false |

错误模型：`AnythingApiException`（status / endpoint / requestId / 脱敏 message），400/401/403/404/409/422/429/500 分别可辨；不暴露 Authorization 或文档正文。

### 6.1 05 阶段核实的上游语义（避免误用）

| 端点 | 上游真实行为 | 结论 |
|---|---|---|
| `POST /v1/workspace/new` | 成功返回 `{workspace, message}`；失败返回 **HTTP 400** 且 `{workspace:null, message}` | 失败原因读 `message`，不是 `error` |
| `POST /v1/workspace/:slug/update` | 「All keys are optional and will not update unless provided」 | 局部更新；未设置字段必须不下发 |
| `DELETE /v1/workspace/:slug` | 成功 200 空体；slug 不存在时 **400**（非 404） | 400 → false，不抛异常 |
| `POST /v1/workspace/:slug/update-pin` | 接受 `docPath` + `pinStatus`，是**文档固定**；返回 `{message}` | **不是空间固定**；`workspaces` 表无 `pinned` 列 |
| `GET /v1/workspace/:slug` | 返回 `{workspace:[…]}`（数组，来自 `_findMany`），含 `documents`/`threads` | `workspace` 字段可能是数组，解析需容错 |

### 6.2 05 阶段新增 IPC 契约

| 名称 | 方向 | 字段 |
|---|---|---|
| `anything.workspace` | ToWeb | `error`/`item`/`ok`/`requestId` |
| `anything.workspace.deleted` | ToWeb | `error`/`ok`/`requestId`/`slug` |
| `anything.workspace.create` | ToHost | `name`/`requestId` |
| `anything.workspace.open` | ToHost | `slug`/`requestId` |
| `anything.workspace.update` | ToHost | `slug`/`settings`/`requestId` |
| `anything.workspace.delete` | ToHost | `slug`/`requestId` |
| `chat.send` | ToHost | `text`/`requestId`/`mode`/`attachmentIds`/`rag`(`off|chat|query`)/`workspace`（08 新增后两项） |
| `chat.retrieval` | ToWeb | `requestId`/`state`(`searching|found|empty|error`)/`count`/`workspace`/`query`/`message`/`sources[]` |
| `settings.resources` | ToHost/ToWeb | 无参读取；带 `root` 时保存（空串恢复默认）。回包：`root`/`defaultRoot`/`origin`/`writable`/`ideBytes`/`modelBytes` |
| `settings.resources.open` | ToHost | 在资源管理器中打开资源目录 |
| `settings.developer` | ToHost | `enabled`；`settings.state` 回包带 `developerMode` |
| `settings.embedding` | ToHost/ToWeb | 无 `provider` 时读取；带 `provider` 时保存（可选 `key` / `clearKey`）。回包：`provider`/`providers[]`/`model`/`baseUrl`/`batchSize`/`topN`/`similarityThreshold`/`dimensions`/`keyPresent`/`configPath`/`needsRestart` |
| `settings.embedding.test` | ToHost/ToWeb | 请求一次真实探测；回包 `settings.embedding.diagnostic`：`modelPresent`/`cacheBytes`/`keyPresent`/`reachable`/`latencyMs`/`error` |
| `anything.restart` | ToHost | `stop` + 400 ms + `start`。换嵌入提供方后唯一能让新环境变量生效的路径 |
| `anything.embedding.plan` | ToHost/ToWeb | 只要计划不动向量：回包 `state=plan`，带 `mode`/`reason`/`explanation`/`documents`/`vectorCount`/`recorded` |
| `anything.embedding.rebuild` | ToHost/ToWeb | `force` 可跳过"无需重建"。执行中发 `anything.embedding.progress`（三句，因为上游是一次同步调用），结束后回包 `state=done`，带 `before`/`after`/`purgedCacheFiles` |
| `anything.embedding.progress` | ToWeb | `slug` + `message` |

### 6.3 06 阶段新增客户端方法与 IPC 契约

文档库（全部经 `AnythingClient`，无裸 HTTP）：

| 方法 | 路径 | 返回 DTO | 说明 |
|---|---|---|---|
| `ListDocumentsAsync` | `GET /v1/documents`（可选 `folder`/`offset`/`limit`） | `DocumentLibrary` | 不带 folder 是整棵树；带 folder 是扁平一页 |
| `ListFolderAsync` | `GET /v1/documents?folder=X` | `DocumentFolderPage` | `documents`/`totalCount`/`hasMore` |
| `GetDocumentAsync` | `GET /v1/document/:name` | `LibraryEntry?` | 单条元数据（不含正文） |
| `CreateFolderAsync` | `POST /v1/document/create-folder` | `OperationResult` | 空名由界面拒绝 |
| `RemoveFolderAsync` | `DELETE /v1/document/remove-folder` | `OperationResult` | — |
| `MoveFilesAsync` | `POST /v1/document/move-files` | `OperationResult` | 只移动文档库文件，不影响空间成员 |
| `RemoveDocumentsAsync` | `DELETE /v1/system/remove-documents` | `OperationResult` | 传 docpath 数组 |
| `UpdateEmbeddingsAsync` | `POST /v1/workspace/:slug/update-embeddings` | `EmbedUpdateResult` | **唯一真正入库的调用** |
| `PinDocumentAsync` | `POST /v1/workspace/:slug/update-pin` | `bool` | 文档级固定（不是空间固定） |
| `AcceptedFileTypesAsync` | `GET /v1/document/accepted-file-types` | `AcceptedFileTypes` | 扩展名白名单由此推导 |
| `MetadataSchemaAsync` | `GET /v1/document/metadata-schema` | `MetadataSchema` | 元数据字段不硬编码 |
| `UploadLinkAsync` | `POST /v1/document/upload-link` | `ImportResult` | 异步，需轮询 |
| `UploadRawTextAsync` | `POST /v1/document/raw-text` | `ImportResult` | 标题会被上游 slug 化 |
| `ListWorkspaceMembersAsync` | `GET /v1/workspace/:slug` → `documents` | `List<WorkspaceMember>` | 成员带 `pinStatus`/`watched`/`metadata` |

宿主侧（不经上游，由 `AnythingDocumentsBridge` 计算）：

| 能力 | 依据 | 说明 |
|---|---|---|
| 搜索 / 排序 / 分页 | 整棵树 + 宿主内存 | 上游只有文件夹维度的分页，没有搜索与排序 |
| 重复检测 | `DocumentIndex` 的 SHA-256（强）+ 名称/大小（弱） | 上游会为同一份文件生成新 docId 与新向量集，自己不做去重 |
| 预览 | `custom-documents/<slug>-<uuid>.json` 的 `pageContent` | 拒绝 `..`/绝对路径/超过两段；单次上限 12 万字符 |
| 打开原文件 | `url: "file://<绝对路径>"` | 仅在用户按键后 `Process.Start(UseShellExecute)`；文件不存在则不给按钮 |

| IPC 名称 | 方向 | 字段 |
|---|---|---|
| `anything.documents` | ToWeb | `error`/`folders`/`folder`/`hasMore`/`items`/`itemsCount`/`limit`/`offset`/`ok`/`requestId`/`totalCount`/`view` |
| `anything.documents.imported` | ToWeb | `duplicates`/`error`/`importedCount`/`ok`/`requestId`/`skippedCount` |
| `anything.documents.members` | ToWeb | `error`/`items`/`itemsCount`/`ok`/`requestId`/`slug` |
| `anything.documents.duplicates` | ToWeb | `error`/`files`/`ok`/`requestId` |
| `anything.documents.preview` | ToWeb | `canOpenOriginal`/`docAuthor`/`description`/`docSource`/`error`/`location`/`ok`/`originalPath`/`published`/`requestId`/`text`/`title`/`tokenCountEstimate`/`truncated`/`url`/`wordCount` |
| `anything.documents.list` | ToHost | `folder`/`limit`/`offset`/`requestId`/`search`/`sort`/`view` |
| `anything.documents.members` | ToHost | `requestId`/`slug` |
| `anything.documents.duplicates` | ToHost | `files`/`requestId` |
| `anything.documents.preview` | ToHost | `location`/`requestId` |
| `anything.documents.open` | ToHost | `location`/`requestId` |
| `anything.documents.import` | ToHost | `duplicatePolicy`/`files`/`folder`/`metadata`/`requestId`/`workspaces` |

### 6.3 09 阶段新增 IPC（轨迹与通用设置）

| 名称 | 方向 | 字段 |
|---|---|---|
| `trajectory.get` | ToHost | `conversationId`（空 = 当前对话）/`requestId` |
| `trajectory.clear` | ToHost | `requestId` |
| `trajectory.state` | ToWeb | `ok`/`requestId`/`conversationId`/`title`/`updatedAt`/`turns[]`/`stats{rounds,toolCalls,inputTokens,outputTokens,durationMs}` |
| `settings.embedding` | ToWeb（追加字段） | `modelPath`（native 权重目录）/`modelPresent` |

`turns[]` 的形状（落盘契约，页面与 `TrajectoryProbe` 共同断言）：`requestId`/`at`/`mode`/`model`/`connection`/`user`/`steps[]`/`durationMs`/`rounds`/`toolCalls`/`inputTokens`/`outputTokens`/`cachedTokens`/`cancelled`/`error`；`steps[]` 为 `kind`(`system|user|context|assistant|tool`)/`label`/`text`/`name`/`args`/`ok`/`ms`/`round`/`final`。

### 6.4 25 阶段新增 IPC（任务引擎）

| 名称 | 方向 | 字段 |
|---|---|---|
| `settings.chatEngine` | ToHost | `engine`：`native`（默认）｜`dsh` |
| `settings.state` | ToWeb（追加字段） | `chatEngine`/`dsh{available,reason,root,patch,node}`/`version` |

`chatEngine` 只影响 Agent 与搜索：普通对话始终走原生流式，因为 dsh 没有逐 token 输出。
切到 `dsh` 前宿主会先探测运行时；探测不到就回 `settings.error` 并保持原值——把用户切到一个
只会报错的引擎上，比不让切更糟。

### 6.5 25 阶段新增 IPC（会话日志 = 聊天与轨迹的单一真源）

| 名称 | 方向 | 字段 |
|---|---|---|
| `chat.transcript` | ToWeb | `conversationId` / `entries[]{seq,role,text,at,toolName,ok,deltaCount,ttftMs}` / `reason`(`open`｜`turn`｜`request`) / `source`(`log`｜`empty`) |
| `chat.transcript.get` | ToHost | `conversationId` |

`chat.transcript` 的内容由 `session.v4.jsonl` 推导（`SessionChat.Transcript`），不是另存一份聊天记录。
`reason` 决定界面行为：`open`/`request` 重画气泡，`turn` 只更新缓存——那一轮刚流完的气泡带着
引用角标与操作按钮，重画会把它们丢掉。

## 7. 补丁清单（上游文件改动登记）

| 编号 | 文件 | 原因 | 移除条件 | 阶段 |
|---|---|---|---|---|
| P-001 | `server/utils/boot/index.js`、`collector/index.js` | 上游未绑定 host，需 `127.0.0.1` | 上游支持 host 配置 | 02（已应用） |
| P-002 | `server/index.js` | `NODE_ENV=production` 托管 `public` 并回退 `MetaGenerator`，headless 需跳过 | 上游提供 headless 开关 | 02（已应用） |
| P-003 | `server/utils/helpers/updateENV.js` | `dumpENV()` 在 `NODE_ENV=production` 时把明文 `SIG_KEY`/`SIG_SALT` 写进安装目录 `.env`；改为设 `STORAGE_DIR` 时写 `<STORAGE_DIR>/runtime.env` | 上游支持数据目录隔离 | 03（已应用，补丁文件 `0005-no-env-in-install-dir.patch`） |
| P-004 | `collector/package.json`、`collector/yarn.lock` | `#main` Git 依赖每次安装都执行 `git ls-remote`；改为同一提交的不可变 codeload tarball + SHA-1/SHA-512 | 上游改用不可变 tarball 或发布同源码 npm 包 | 02（已应用） |
| P-005 | `server/endpoints/agentFlows.js` | `POST /agent-flows/:uuid/run` 被注释，若 12 阶段需要手动运行 | 上游恢复该路由 | 12（未实施） |
| P-006 | `collector/utils/constants.js`、`collector/utils/files/index.js` | 上传落盘默认写进安装树（`collector/hotdir`），安装目录可能只读 | 上游支持外部 hotdir | 06（已应用，`0006-collector-hotdir-outside-install.patch`） |
| P-007 | `server/endpoints/system.js`、`server/prisma/schema.prisma`、`server/utils/prisma/index.js` | 数据库位置与删除路径要跟随 `STORAGE_DIR`，否则会去找安装树 | 上游支持 `DATABASE_URL` | 06（已应用，`0007-prisma-database-url-from-env.patch`） |
| P-008 | `server/utils/EmbeddingEngines/native/index.js` | 嵌入模型默认从 Hugging Face hub 下载，部分网络不可达 | 上游提供 `remoteHost` | 06（已应用，`0008-embedding-model-host.patch`） |
| P-009 | `server/endpoints/api/workspace/index.js` | `vector-search` 仅为复用 `embedTextInput` 就构造聊天 Provider，无云 Key 时恒 500 | 上游把嵌入与聊天解耦 | 06（已应用，`0009-vector-search-without-chat-provider.patch`） |
| P-010 | `server/utils/EmbeddingEngines/native/index.js` | 模型缓存硬编码在 `STORAGE_DIR/models`，桌面端无法跨数据根复用一个已下载模型 | 上游支持独立的模型缓存目录 | 08（已应用，`0010-embedding-model-dir.patch`） |
| P-011 | `server/endpoints/api/workspace/index.js` | API Key 面拿不到某个工作空间的向量数：`GET /v1/workspace/:slug` 与 `GET /v1/workspaces` 只返回行数据，真正的计数端点在管理员/经理会话后面，于是宿主只能显示 0 | 上游在 workspace 响应里带上 `vectorCount` | 07（已应用，`0011-workspace-vector-count.patch`） |

补丁以 `services/anythingllm/patches/*.patch` 形式存放；`refresh.ps1 -Reference <path> -ApplyPatches` 重新复制后按文件名顺序应用，`UPSTREAM.json` 记录当前源码树 SHA-256。
