# 轨迹视图与运行统计

这一层解决的是一个具体抱怨：「我看不到这些东西」。
用户给的两张参考图来自 DeepSeek Harness 的界面——顶部一条彩色时长带、轮次与步骤的
开关、行内的路径、以及输入框下面那行 `1 轮 1 步 · 55 tok/s | 10.4K tok · 缓存命中 18% | 1%`。

结论先说：**形状照做，数字必须来自真实事件。** 没有的东西不加装饰，而是说明它没有。

---

## 1. 线上格式：一个先修掉的隐性错误

页面读 `turn.steps`，C# 侧的类型属性是 `Steps`。宿主用默认的 `JsonSerializer` 序列化，
键名是 PascalCase，于是页面拿到的 `steps` 是 `undefined`。

两种症状看起来毫不相干，根因是同一个：

- 轨迹页「有轮次、正文是空的」——统计条来自匿名对象（小写），行来自 `Steps`（大写）。
- 聊天气泡只剩一个空框——`ChatEntry.Text` / `OllamaChatTurn.Content` 同样是大写。

修法不是逐处投影，而是**给线上格式一个唯一来源**：`Ipc/WireJson.cs`。
`Send()` 用它序列化，`camelCase` + 中文不转义。`IpcProbe` 里加了一条断言，
字段名再退回 PascalCase 会当场失败。

> 这条错误的教训：两边都「看起来正常」时，只有格式本身可以被断言。

---

## 2. 时长带

`#trailTime` 是三条泳道：**输入 / 模型 / 工具**。

- 每一步的 `atMs` 是它相对本轮开始的偏移，来自事件时间戳（实时是 `Now()-start`，
  读回是 `item.Time - turnStartTime`）。
- 每一步的 `ms` 是它自己花的毫秒：工具是「发起 → 返回」，模型是
  `AssistantStream.SpanMs(stream)`——首 token 到末 token 的真实间隔。
- 归一化用「这些步骤实际占掉的毫秒」，不用整轮时长：老记录没有 `atMs` 时，
  按 115 秒铺开会把 21 步全挤在最左边，看起来像一条线而不是一张图。

点任意一块会滚到对应的行并闪一下——图是用来找那一处的，不是装饰。

`AssistantStream.SpanMs` 跳过空增量：空串是边界，不是 token，和 `FirstTokenTime` 说同一件事。

## 3. 四个开关

| 开关 | 关掉之后 |
| --- | --- |
| 时长 | 不画时长带（列表不动） |
| 轮次 | 不再按轮分组，步骤连成一条（`trailFlatHtml`） |
| 步骤 | 只留一问一答，系统提示/上下文/工具不画，并说明「只显示一问一答」 |
| 子调用 | 只剩 `step.sub === true` 的行——本版永远没有 |

「子调用」这一项是**空的，而且明说空的**：本版 Agent 没有子代理，工具都由主进程直接执行。
按钮保持可点，点开后会得到一句解释，而不是一个假装有内容的筛子。

四开关存进 `state.prefs`（`trailTime` / `trailRounds` / `trailSteps` / `trailSubs`），
与主题、字号同一条路径，不写进 `chat-settings.json`。

## 4. 轮次与行

轮次头从卡片改成一条淡色横带：一页十几轮，卡片边框会把列表切碎。

行是四列：**类型 / 内容 / 路径 / 耗时**。

- 工具行的路径从参数 JSON 里按 `file_path|path|filePath|target_file|absolute_path|src|dest|cwd`
  取，取不到就留空，不猜。
- 没有耗时不写「—」：二十行都挂一个破折号会把真正有数字的那几行埋掉。
- 首字延迟与增量数留在助手行的小字里（`首字 820 ms · 37 增量`），它们回答
  「等了多久」和「是流畅还是卡顿」。

## 5. 输入框下面那一行

```
⟳ 1 轮 21 步 · 2 tok/s      ▦ 5.2K tok      ◔ 2%
```

| 字段 | 来源 |
| --- | --- |
| 轮 / 步 | `trajectory.state.stats`（`rounds` / 新增的 `steps`），由会话日志推导 |
| tok/s | `chat.usage.tokensPerSecond`（这一轮 output ÷ 耗时） |
| 累计 token | `chat.usage.totals` |
| 缓存命中 | `totals.cachedTokens ÷ totals.inputTokens`，没有就不显示 |
| 上下文 | 上一次请求真实发出去的 `inputTokens` ÷ 模型上下文窗口；没有元数据时退回估算并标 `~` |

上下文占用改成用「上一次请求的 inputTokens」，不再扫聊天区字符：后者只有几百，
而真实输入是 1.4K，差一个数量级，显示百分比会比实际小得多。

这一行常驻，不再是开发者模式的专属：它回答「这次对话花了多少」，
而接口、地址、注入量那些「调得对不对」仍然只在开发者模式里出现。

---

## 6. 没有做

- 子调用/子代理：没有实现，开关如实显示为空。
- 缓存命中的数据只在 provider 真的回报 `prompt_cache_hit_tokens` 时出现；
  老会话没有这个字段，那一格就不画。
- 时间轴没有「绝对时钟」刻度：跨轮比较要看轮次头里的 `HH:mm:ss`。

## 7. 验收

```
IpcGen        up to date (81 events, 101 commands)
IpcProbe      35 项（含 wire 格式：camelCase、中文不转义）
TrajectoryProbe 58 项（含 atMs 落在首 token、SpanMs 跨度）
WebProbe      355 项（含 [18] 四开关真的改变视图、[21] 统计行来自真实事件）
```

截图工具：`tools/WebProbe/shot.mjs`。它把页面在 jsdom 里渲染成静态快照
（CSS 内联、脚本移除），再交给 Edge 无头模式出图。为什么不用抓屏：
WebView2 走 GPU 合成，后台窗口抓到的是黑块，预览接口在遮挡时直接抛 `0x8007139F`。
数据来自 `publish/stage10/app-data/sessions/<folder>/trace.json`——是用户自己的那轮
「写纳西妲恋爱小说」，21 步、10 次工具调用、115 秒。
