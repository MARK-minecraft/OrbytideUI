# 会话日志与计时流（白盒复用 DeepSeek Harness）

这份文档回答一件事：`prototype\Session\` 与 `session.v4.jsonl` 里的每一个决定，分别来自
DeepSeek Harness 的哪一段源码；哪些是逐条照搬，哪些是我们自己的补充，哪些**没有**搬。

上游版本：`@deepseek-ai/dsh@0.2.2-rc.5`，源码取自 `deepseek-ai/deepseek-harness` master
（tarball 51.8 MB，解压 254 MB）。上游许可：MIT，全文在 `licenses\deepseek-harness-LICENSE.txt`。

> TypeScript 与 C# 的类型系统不同，**不存在把 `.ts` 贴进 `.cs` 这回事**。这里做的是逐语义移植：
> 同一个事件词汇表、同一份连号契约、同一条压缩规则、同一种拒绝策略。凡是不能一比一的地方，
> 下面第 4 节逐条写明。

## 1. 存储契约（照搬）

| 决定 | 上游出处 | 我们的实现 |
| --- | --- | --- |
| 一份会话 = 一个 JSONL 文件，第一行是头 | `session-persistence-jsonl/src/format.ts` | `Session/SessionLog.cs` |
| 头行字段 `type:"session"`、`version`、`id`、`createdAt`、`isSeeded`、`delegationDepth`，可选 `cwd/parentSession/origin/agentPreset` 不存在就不写 | 同上 `HeaderLine` + `HEADER_REQUIRED_KEYS` | `Session/SessionFormat.cs` `SessionHeader.ToLine` |
| 文件命名 `session.jsonl`（v0）/`session.vN.jsonl`（v≥1） | `session-format/src/filename.ts` | `SessionFormat.LogFilename` |
| 事件信封 `{type, seq, time, data, ignorable?, surfaceOp?, sourceEventSeqs?}` | `core/session/src/types.ts` `SessionEvent` | `Session/SessionEvent.cs` |
| `seq` 连号，且等于日志长度 | `session.ts`「the `seq = log.length` contiguity contract」 | `SessionLog.Open/Append` 双向校验 |
| `time` 是 Unix epoch 毫秒 | 同上 | 同上 |
| 只有产生模型消息的事件能带 `surfaceOp`，边界事件不能带 | `types.ts` 的条件类型 + `append` 运行时校验 | `SessionSurface.ValidateIntent` |
| `replace{startSeq,endSeq}` 必须声明所有被遮蔽节点 | `surface.ts` 的 coverage 规则 | `SessionSurface.FoldNodes` |

## 2. 事件词汇表（照抄）

`Session/SessionEvent.cs` 里的 `SessionEventTypes.Known` 与上游
`core/session/src/known-event-types.ts` 的 `KNOWN_SESSION_EVENT_TYPES` 是同一份清单（66 条）。
用途也一样：**读侧遇到清单外的事件，只有在它带 `ignorable` 时才允许跳过**；否则整份拒绝。
理由照搬上游原文：静默跳过一条必填事件，会把后面的日志解释错。

我们实际写入的类型只有这些：`session/title`、`turn/start`、`turn/end`、`step/start`、`step/end`、
`system/message`、`user/message`、`assistant/message`、`tool/call`、`tool/result`、
`request/header`、`request/context`。

## 3. 计时流（这一块最值钱）

上游 `packages/llm/llm/src/assistant-stream.ts` 把一次模型流的每一次增量连同时间戳压成：

```
{ type: "text-chunks", time0, index, dt: [间隔...], texts: ["你","好"] }
{ type: "reasoning-chunks", ... }
{ type: "tool-call-chunks", time0, index, dt, id, name?, args: [...] }
{ type: "chunk", time, chunk }          // block-start / block-end / usage / finish
```

`prototype/Session/AssistantStream.cs` 逐条对齐了这些规则：

- 只有**同类型、同 index**（工具调用还要求同 `id`、`name` 的有无与取值都相同）、
  且间隔能被安全表示（`previous + gap === next`）的连续增量，才并进上一条 run；
- `dt` 只记间隔，绝不把增量边界粘平；
- 空 `id` 或空 `name` 的 `tool-call-delta` 原样记为 `chunk`（上游同样不打包）；
- 展开（`Expand`）能还原每一次原始的 `time`；
- `FirstTokenTime` = 第一个**非空**增量（或带 name 的工具调用）的时间。这就是 TTFT。

这份时间不是估算：`ChatPipeline` 在每吐一个字符时推进一次，落盘之后轨迹页与聊天气泡都用它。
「首字 820 ms」这句话在当时是事实，重启之后仍然是。

## 4. 我们补的（上游没有）

1. **`turn/start.data.requestId`**。上游只写 `{turn}`，靠轮次号关联；我们需要请求号做幂等去重
   （同一请求被重复记录时读侧保留最后一次）。读侧忽略未知字段，这是文档化的扩展。
2. **`user/message` 的 `label`**（顶层）与 `source.form:"notice"` 用于检索片段/附件摘录。
   上游用 `source.kind` 区分人类与合成上下文，我们沿用 `kind`，`label` 是给人看的。
3. **usage 的挂法**：上游把 usage 挂在产生输出的那条 `assistant/message` 上。我们的 token 是
   **整轮合计**，所以只能挂在最后一条助手消息上。这是"整轮"与"每步"的真实差异，不伪造分摊。
4. **一轮一个批次落盘**。上游逐事件追加 + checkpoint；我们是整轮一次 append + `flush(true)`。
   差别只在崩溃粒度：进程在生成中被杀，这一轮不会出现在日志里（`chat.json` 仍有一份文本）。
5. **读侧去重与 60 轮上限**。上游日志无限增长；轨迹页是给人看的，所以读的时候取最后 60 轮，
   同一 requestId 只保留最后一次。磁盘上一条不删。

## 5. 没有搬的（明确不做）

- **代际迁移链**（`session-format-v0-to-v1` … `v3-to-v4`）。只读 v4；读到更老的版本会明确报
  「这份会话是 vN，本程序只会读 v4（没有带迁移链）」，而不是猜。
- **fork / seed / subagent**：`parentSession`、`isSeeded`、`origin`、`delegationDepth` 字段在
  头里保留，但我们不产生这类会话。
- **surface 的 message projection**（`image/offload`）与压缩的 `replace` 写入：折叠与校验都实现了
  （`compaction` 事件写进来会正确遮蔽），但产品里还没有哪条路径去写 `replace`。
- **zstd 压缩日志**：只写明文 `.jsonl`。理由是这些文件是给人 `notepad` 打开的。

## 6. 验收

```
tools\TrajectoryProbe      53 项  （格式契约、连号、截断修复、未知事件、计时流压缩/展开、surface 替换）
tools\WebProbe             339 项 （含 [20] 聊天记录来自日志：气泡、工具 chip、首字延迟、忙时不重画）
tools\run-tests.ps1        1067 checks passed in 120.7s
```

`TrajectoryProbe` 编译的是**产品同一份源码**（`prototype\Trajectory.cs`、`prototype\Session\*.cs`），
不是另写一遍规则——否则「探针绿、产品红」只是时间问题。

## 7. 看得见这一层（第 26 轮）

上面的日志与计时流解决的是「事实在不在」；这一轮解决的是「事实看不看得见」。

- **线上格式统一为 camelCase**（`Ipc/WireJson.cs`）。在此之前，页面读 `step.steps`
  拿到的是 `undefined`——轨迹页因此「有轮次没正文」，聊天气泡因此只剩空框。
  这不是两个 bug，是一个：两侧都「看起来正常」，只有格式本身能断言。
- **时长带**：输入/模型/工具三条泳道，`atMs` 定位、`ms` 定宽。模型段用
  `AssistantStream.SpanMs`（首 token → 末 token），不是估算。
- **四个视图开关**：时长、轮次、步骤、子调用。子调用是空的且明说空的——
  本版没有子代理，不拿一个假筛子糊弄。
- **输入框下面那行**：轮/步、tok/s、累计 token 与缓存命中、上下文占用。
  上下文改用「上一次请求真实发出去的 inputTokens」，不再扫聊天区字符。

验证：`IpcProbe 35` / `TrajectoryProbe 58` / `WebProbe 355`，Debug 与 Release 均 0 警告。
截图见 `tools/WebProbe/shot.mjs`（jsdom 快照 + Edge 无头），数据是用户自己的那轮
「写纳西妲恋爱小说」。
