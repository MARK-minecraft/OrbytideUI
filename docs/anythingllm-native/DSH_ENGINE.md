# DeepSeek Harness：实测、接缝与为什么它不当聊天引擎

日期：2026-12-06　｜　版本：dsh `0.2.2-rc.5`（npm dist）／上游 master `0.2.3-alpha.4`（源码）　｜　Node 24.23.0

这份文件只写**跑过的东西**。下面每一个数字都有对应的命令和输出；没有跑通的，标注"未验证"。

---

## 一、结论（先看这段）

1. **dsh 能作为 Agent/搜索引擎接进来，桥已落地并跑通真实一轮**（Ollama + `deepseek-r1:8b`，
   42.7 秒，两字回答）。入口是 `dsh --profile headless --json`，输出 NDJSON。
2. **它不能当普通对话的引擎**：`--json` 是**提交点投影**，文本与思考都在 agent 一步
   提交之后才成块出现，没有逐 token 流。接上去的体感是"安静很久，然后整段出现"。
   原生路径现在能逐字出、能看速率，这个差距不是优化能补的——它来自上游的设计。
3. **不能随包分发运行时**：`npm i @deepseek-ai/dsh` 装完是 **1.4 GB** `node_modules`，
   另需 Node 24（本机与发布包里的 node.exe 都是 22，`engines` 要求 `>=24.9`）。
   所以引擎做成**可选**：运行时在哪，`Agent 与搜索模式` 就出现在哪；没有就明说缺什么。
4. **默认仍是原生流式**。把默认值改成 dsh 等于用"整段出现"换"上游工具生态"，
   这个交换该由用户点，不该由构建替他决定。

---

## 二、实测数据

| 项目 | 实测 | 怎么测的 |
|---|---|---|
| Node 版本要求 | `engines.node: ^24.22.3 \|\| >=26.13.1`；22 只 WARN | 包 `package.json` |
| Node 24.23.0 能否跑 | 能，`dsh --help` 正常 | `node.exe lib/bin.js --help` |
| 冷启动（`--help`） | **21.1 s** | 首次运行，profile 需要展开 |
| 冷启动（一次 run） | **7.8 s**（模型未配置，直接报缺 Key） | `--json "say hi"` |
| 真实一轮（Ollama 8B） | **98.4 s**，`thinking` 一整块 + `text` 一整块 | `--patch ollama.patch.yml` |
| 续同一会话（第 2 轮） | **38.8 s**，`cacheReadTokens: 982` | `--session-id session-fd16…` |
| 桥跑真实一轮 | **42.7 s**，`DshEngineProbe` 的 `[4b]` | `ORBYTIDE_DSH_REAL` |
| 依赖体积 | **1.4 GB** `node_modules`（338 个 `@deepseek-ai/*` 包） | `du -sh node_modules` |
| 上游源码 tarball | 51.8 MB（codeload 直连约 20 KB/s；`ghfast.top` 镜像约 250 KB/s） | `gzip -t` 通过 |
| 解压后源码 | 254 MB，含 424 个可 vendor 的包（VM 上算过的闭包） | 见交接文件 |

**"没有逐 token 流"的证据**在源码里，不在文档措辞里：

```ts
// packages/bundle/headless/src/json-stream.ts
case 'assistant/message':
  for (const block of event.data.message.content) {
    if (block.type === 'reasoning') write({ type: 'thinking', text: block.text })
    else if (block.type === 'text') write({ type: 'text', text: block.text })
  }
```

它订阅的是 `session/event`，而写进 session 的是**已提交的** `assistant/message`。
文件头写得很直白："Every projected event is a commit point"。所以这不是配置问题，
换 `sdk`（JSON-RPC）也一样——`session.event` 送的是同一批事件。

---

## 三、线上格式（线上契约，逐字来自真实运行）

```jsonl
{"type":"session","sessionId":"session-fd16d879-…","cwd":"C:\\work"}
{"type":"status","phase":"turn_start","turn":1}
{"type":"status","phase":"step_start","turn":1,"step":1}
{"type":"thinking","text":"用户要两个字。"}
{"type":"tool_call","callId":"c1","tool":"read","input":{"path":"a.txt"}}
{"type":"tool_result","callId":"c1","status":"completed","result":"ok"}
{"type":"text","text":"\nReceived"}
{"type":"status","phase":"step_end","turn":1,"step":1,"usage":{"inputTokens":981,"outputTokens":454,"totalTokens":1436,"cacheReadTokens":1}}
{"type":"status","phase":"turn_end","turn":1,"reason":{"kind":"completed"}}
{"type":"final","sessionId":"session-fd16…","reason":{"kind":"completed"},"text":"\nReceived"}
```

失败的一轮**没有** `error` 事件，而是 `turn_end.reason.kind = "error"` 加上一条空文本的
`final`——所以"流格式正确"不等于"这一轮成功"，必须看 `final.reason` 与退出码：

```jsonl
{"type":"status","phase":"turn_end","turn":1,"reason":{"kind":"error","error":{"message":"…","code":"MISSING_CREDENTIAL"}}}
{"type":"final","sessionId":"…","reason":{"kind":"error","error":{"message":"…"}},"text":""}
```

`error` 事件只在 runner 自己失败时出现（未知 `--session-id`、语法错误、插件加载失败）。

其它必须知道的边界：

- 每个字符串 ≤ 8 KiB，行长 ≤ 32 KiB，超长标 `truncated`；**只有 `final` 不截断**——
  所以最终回答以 `final.text` 为准，前面按块发出的可能被切过。
- `--json` 下 stdout 只有 NDJSON；诊断在 stderr（`dsh: …` 与 `dsh: reasoning: …`）。
- 一次调用一个任务，跑完即退（退出码 0/1）。要连续对话只能 `--session-id`。
- headless **没有在线审批通道**：`--permission-mode workspace-write` + `--approval-policy never`
  是这一路唯一说得通的选择，代价是本应用那套"逐个工具弹确认"在 dsh 模式下不生效。

---

## 四、桥的实现（`prototype/DshEngine.cs` + `DshEvents.cs` + `ChatPipeline.Dsh.cs`）

```
MainWindow.SendChatAsync
  └─ ShouldUseDsh(mode)                      设置= dsh 且 mode ∈ {agent, search} 且 Locate().Available
       └─ SendChatDshAsync                   同一套外壳：会话目录、轨迹、chat.started/retrieval
            └─ DshEngine.RunAsync            node bin.js --profile headless [--patch p] --json …
                 ├─ stdout 逐行 → DshEventMapper.Parse → OnDshEvent
                 │    text → chat.delta       thinking → chat.thinking
                 │    tool_call/tool_result → agent.tool（按 callId 配对名字）
                 │    status step_end → 累加 usage → chat.usage
                 │    final → 本轮文本与 reason
                 └─ 取消 → 杀整棵进程树（job object + Kill(entireProcessTree)）
```

几个刻意的决定：

- **任务走 stdin**（参数是 `-`），不是命令行：长提示词会撞命令行长度上限。
- **`--patch` 必须排在内层参数之前**。放到 `--json` 后面会被当成 headless 自己的选项，
  换来 `unknown option '--patch'`（`DshEngineProbe [4b]` 就是这么红的）。
- **会话号跟对话目录一起走**：`sessions/<folder>/dsh-session.txt`。会话被移动、删除、回收时，
  这个 id 不需要另一套清理逻辑。
- **并发只有一个**：dsh 的会话文件跨进程独占写，所以 `RunAsync` 对第二次调用直接拒绝并说明，
  而不是排队（排队会让第二次调用等 20 分钟才发现自己被吞了）。
- **todo**：`--permission-mode` 目前固定 `workspace-write`，没有把本应用的权限表映射过去；
  dsh 模式下工具确认不弹窗，这一点在设置页如实写了。

---

## 五、怎么让它跑起来（可选，不装就没有这一项）

```
%LocalAppData%\OrbytideUI\dsh\
  node.exe                                   ← Node ≥ 24.9（22 会 WARN，构建/运行可能出问题）
  node_modules\@deepseek-ai\dsh\lib\bin.js   ← npm i @deepseek-ai/dsh@0.2.2-rc.5 的产物
  routes.patch.yml                           ← 模型路由（见下）
  home\                                      ← DSH_HOME，会话与 profile 落在这里
```

`routes.patch.yml`（把模型指向本机 Ollama；换成 DeepSeek 官方只需 `apiKeyEnv: DEEPSEEK_API_KEY`
和 `provider: deepseek-official`）：

```yaml
- id: llm-pi-ai
  config:
    providers:
      ollama:
        displayName: Ollama
        api: openai-completions
        baseURL: http://127.0.0.1:11434/v1
        apiKeyEnv: OLLAMA_API_KEY
        models:
          - id: 'deepseek-r1:8b'
            contextWindow: 32768

- id: agent-default-model
  config:
    provider: ollama
    model: 'deepseek-r1:8b'
```

也可以用 `ORBYTIDE_DSH_RUNTIME` 指向别处的运行时。设置页 → 通用设置 → 任务引擎，
会显示探测到的路径、Node 版本与路由文件；探测不到就把原因和路径一起写出来。

**安装不需要改本应用的任何文件**，也不需要重新构建。

---

## 六、源码级 fork 的真实状态（不要把它说成已完成）

做过的：

- 上游 `master@2026-12-06` tarball 已下载、解压、校验（51.8 MB → 254 MB）；
- `composition.md`、`bundle/headless`、`bundle/base`、`json-stream.ts`、`startup.ts` 已读到位：
  模型路由行 id（`llm-pi-ai`、`agent-default-model`）、`--patch` 层语义、事件投影规则都已确认；
- 真要 patch 的地方目前是 **0 个文件 / 0 行**——桥全部在宿主侧，没有改上游一行。

**没有做的**（诚实记账）：

- 没有把 424 个包的 vendor 子集签进仓库：它在 VM 上生成过（157 MB），本机没有；
- 没有在 Windows 上跑通 `pnpm install && pnpm run build`（1.4 GB 依赖 + TypeScript 6 + 原生模块，
  且上游要求 Node 24）；目前用的是 npm 上的同一版本**已构建产物**；
- 所以现在准确的说法是：**接缝已完成并对着真运行时验证过；"源码级 fork"仍是待办**。
  真要走那一步，路径是：`select-closure` 重算 → vendor 子集入 `desktop/dsh-fork/upstream`
  → `pnpm install/build` → 把产物换进运行时目录 → 重放补丁 → 契约校验 + 真实会话 E2E。

`chat.compact`、RAG 的检索与注入仍走原实现：dsh 有 compaction 包，但把两条压缩链路同时打开
会让"哪份摘要生效"变成两个写者，所以这一轮没有动它。

---

## 七、测试

`tools/DshEngineProbe`（37 项，`run-tests.ps1` 已注册）：

- 运行时探测：缺目录 / 缺 `node.exe` / 缺 `bin.js` 各自给出可读原因；
- 解析：真实运行抓下来的 8 行逐字喂进去，断言 session / thinking / text / usage / final；
- 失败与未知：`final.reason.kind=error` 提取 message、`error` 事件、未知类型不致命、
  工具参数保留 JSON、失败的工具结果标 not ok；
- **真子进程**（stub + 真 node）：成功一轮、会话号回传与落盘、usage 求和、工具计数、
  失败不静默、取消 20 秒内返回、坏行不断流、并发第二个被拒绝；
- 可选 `[4b]`：`ORBYTIDE_DSH_REAL=<运行时>` 时对真 dsh 跑一轮。

全量：**1031 checks / 137.7 s**，Debug + Release 0 警告 0 错误。
