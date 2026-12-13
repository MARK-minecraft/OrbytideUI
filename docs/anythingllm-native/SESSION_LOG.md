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

## 8. 黑窗口根因与兼容渲染（第 27 轮）

**症状**：用户打开 exe，窗口是一块纯黑（窗口背景 #131314）。

**根因**：不是 CSS、不是 JS、不是页面空白——是 WebView2 的渲染进程启动即崩
（`ProcessFailedKind=RenderProcessExited Crashed`），页面永远到不了屏幕。
旧代码里没有任何一处记录这件事，所以表现为"莫名其妙的黑"。此前 gdigrab 抓屏
全黑、`CapturePreviewAsync` 抛 0x8007139F，都是同一件事的侧面。

**修法**（`MainWindow.WebHost.cs`）：
1. **自动降级重试**：首轮渲染进程崩掉时，换独立 profile（`webview2-profile-compat`）
   并以 `--no-sandbox --disable-gpu` 重建 WebView2 重试一次。这不是"优化"，是让
   界面在沙箱/GPU 受限的机器上还能被看见。重建必须换控件实例：WebView2 控件一旦
   创建 core 就不能换环境参数。
2. **兜底遮罩**（`MainWindow.xaml` 的 `BootVeil`）：页面没内容时窗口里写一句人话
   （界面没能加载 / 界面进程崩了正在切换兼容渲染 / 页面是空的），而不是留一块黑。
   自检通过后撤掉。
3. **页面自检**：NavigationCompleted 后 1.2 秒用 ExecuteScriptAsync 读
   `{state, text, kids, bg, errs}` 写日志——"页面到底有没有内容"从此有证据。
4. **启动置顶**：`Activate + Topmost 闪烁`，避免新窗口被浏览器压在底下。
5. **`--shot-dir=` 调试模式**（`MainWindow.Shot.cs`）：置顶放大后用
   `CapturePreviewAsync` 写真窗口 PNG。窗口不被遮挡时这个接口可用，是"窗口里
   不是黑的"的直接证据。

顺带修掉：`setPage('trail')` 不藏 hero（欢迎语+输入框），空对话时轨迹页上叠着
两块内容。

**验证**：IpcProbe / TrajectoryProbe / SessionProbe / AgentToolsProbe / WebProbe 全过；
真窗口截图 `publish/stage12/shots/01-chat.png`（对话页）与 `02-trail.png`（轨迹页）。

## 9. 轨迹「有轮次没正文」的真正根因（第 28 轮）

**症状**（用户两图对照）：聊天页有助手回复和 create_file 工具记录，轨迹页只有
「用户 + 系统」三轮，统计 0 tok 0 ms 0 次调用，时长条是空的。

**根因**：`SessionEvent.IsLosslessJson` 用 `node.ToJsonString(new JsonSerializerOptions{...})`
做校验——自定义 options 没有 `TypeInfoResolver`，`ToJsonString` 把 options 标为只读时
自己先抛异常，于是**校验器本身坏掉**：含 `assistant/message`（带计时流）的整批事件被
「不是无损 JSON」整批拒收。用户+系统不带流，能写进去；助手/工具一进来，整轮丢弃。
表现就是「统计有轮次、正文是空的」——和工单 09 修过的那个症状同形，根因不同。

**为什么探针没拦住**：`TrajectoryProbe` 的 `Assistant()` 之前没推过 delta，
`step.Stream` 恒为空 → `data["stream"]` 是空数组，走的不是出错的序列化路径。
回归用例已补：助手步先推真实 delta 再落盘，坏校验下探针当场 FAIL（已验证）。

**修法**：`IsLosslessJson` 改用不带 options 的 `ToJsonString()`；`SessionLog.Append`
的拒绝消息带上原始序列化异常（之前异常被吞，只能猜）。另给 `TrajectoryStore.Record`
留了落盘诊断行（req/rounds/steps），`--shot-dir` 增 `--probe-chat` 自动发一条消息复现。

顺带澄清「同一 requestId 记两轮」：那是请求失败后的页面重试，读侧按 requestId
去重（保留最后一次），不是双写 bug。
