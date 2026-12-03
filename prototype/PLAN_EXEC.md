# OrbytideUI 详细执行规划（M1 → M3）

> 上游文档：`ROADMAP.md`（做什么）。本文件回答"怎么做"：每个工单的触点、代码级步骤、验证命令、回滚方式、完成定义。
> 每个工单独立可交付，做完即产出一个可双击的副本，并按第 7 节回归清单自测一遍。

## 0.1 进度（2026-11-22）

M1、M2（W2-1～W2-7）、M3（W3-1～W3-4）代码均已落地，构建 0 警告 0 错误；`tools\run-tests.ps1` 一条命令 **255 项全 PASS**（IpcProbe 28 · AgentTools 65 · Session 48 · Log 22 · Proxy 4 · Web 88，另加 IpcGen 同步检查）。`MainWindow.xaml.cs` 已从 3,419 行降到 628 行。发布包内附 `LICENSE.txt`（AGPL-3.0）与 `licenses\`（13 个文件，覆盖 CLR / WebView2 / Node / sing-box / AnythingLLM / NuGet 依赖）。仓库以 `desktop\` 为根，已推送至 GitHub（见 0.2.8、0.2.9）。

| 工单 | 状态 | 落地位置 | 说明 |
| --- | --- | --- | --- |
| W1-1 单实例 | ✅ 代码完成，待人工双击验证 | `InstanceChannel.cs`、`App.xaml.cs`、`MainWindow.ActivateFromOtherInstance/EnsureOnScreen` | `Local\` 互斥量 + `instance.pid` + 命名管道；`--multi` 跳过互斥；无响应时直接正常启动。headless 探针已验证"首实例/次实例/信号/失效 pid"四条路径 |
| W1-2 崩溃兜底 | ✅ | `CrashReporter.cs`、`ChildProcesses.cs`、`App.xaml.cs` | 四类异常均落盘；子进程按 job 句柄统一回收；`crashDump` 可选 minidump；启动时一次性提示上次崩溃 |
| W1-3 启动自检 | ✅ | `Diagnostics.cs`、`DataRoot.cs`、设置页「运行诊断」 | 四路径探针，删除失败不算失败；失败时顶部提示条 + `PROBE FAIL` 日志；`diagnostics.run` 可重测 |
| W1-4 空气泡 | ✅ | `RequestLedger.cs`、`chat.done` 载荷、前端 `chat.done` 分支 | `chat.done` 带 `rounds/toolCalls/okCalls/chars`；空且无工具 → 删气泡并重试一次；有工具 → 保留气泡并说明；取消/报错不重试 |
| W1-5 上下文预算 | ✅ | `TokenBudget.cs`、`AgentContext.cs` | CJK 计权；`maxInputTokens<=0` → 32,768 并置 `budgetEstimated`；预算单位改 token，压缩阈值 70%；胶囊显示"（估算）" |
| W1-6 成本显示 | ✅ | `TryPrice` + `chat.usage.priced/local` + `fmtCost(v,priced,isLocal)` | 未定价显示"未定价"，本机显示"本机"，真免费才 `$0` |

**两处与规划不同的决定（需知会）**

1. **`launch-fresh.ps1` 已改**：默认发布到固定目录 `publish/current`，不再每次 `tryN` + 改 exe 名。单实例互斥量落地后，改 exe 名已无意义；`-Fresh` 保留旧的并排调试方式。发布前脚本会先关闭占用该目录的旧进程，并保留 `webview2-profile`（否则每次启动都丢 cookie、首屏变慢）。
2. **`--multi` 的管道名带 pid 后缀**，与互斥量一致；否则两个调试实例会抢同一个管道。

**剩余待人工验证**（需在真实桌面双击，沙箱内 GUI 进程会被回收）：

1. 连点 5 次图标 → 只有 1 个窗口，最小化后双击能唤起；
2. 设置页「运行诊断」四项全绿；
3. 断网发一句 → 错误卡；恢复后再发 → 摘要显示金额或"未定价"；
4. 关窗后 `tasklist` 无 node / code-server 残留。

## 0.2 追加：模型切换卡顿 + W2-1 消毒（2026-11-22 晚）

### 0.2.1 右上角切换模型会"中断对话"

**根因（已取证）**：`chat-settings.json` 中单个服务商带 **600 个模型**（文件 282 KB）。`SelectModel()` 每次切换都调用 `SendSettingsState()`，把全部服务商与模型序列化后塞进 WebView（约 190 KB 脚本），前端 `settings.state` 又无条件 `renderSettings()`：`renderProviders()` + `renderAllModels()` 在 UI 线程重建 600 行含输入框与按钮的 DOM。正在流式输出时，这一坨同步重建会把渲染线程占满，气泡看起来就停住了（并非请求被取消——宿主从未收到 `chat.cancel`）。

**修法**

1. `SelectModel()` 不再发全量 `settings.state`，只发 `model.selected`（新增 `modelName`、`generating`）；设置页下次打开或 `settings.open` 时自然拿全量。
2. 前端 `settings.state` 惰性渲染：只更新 `state` + `renderTopModel()` + `renderContextChip()`；仅当设置遮罩可见时才 `renderSettings()`，模型菜单打开时才 `renderModelMenu()`。
3. `model.selected` 调 `renderTopModel()`，右上角名称即时更新；若 `requestId` 存在则提示"本轮回答结束后生效"，不触碰当前请求。
4. `chat.done / cancelled / error / usage` 增加 `requestId` 守卫，迟到的旧请求收尾事件不再拆掉新气泡。

### 0.2.2 W2-1 Markdown 消毒（✅ 代码完成）

落地在 `web/index.html` 顶部：`SAFE_TAGS` / `SAFE_ATTR` / `DROP_TAGS` / `RISKY_MARKUP` + `safeStyle` / `safeAttr` / `scrubNode` / `sanitizeHtml` / `mount`。

- `renderMarkdown` 出口接 `sanitizeHtml`，但**仅在源文命中可疑模式时**才解析（每个流式帧都会跑，正常输出零成本）。
- `mount(el, html)` 作为外部数据块的统一入口；已改造工具卡、附件条、诊断块、Agent 轨迹四处。
- 允许 `data-*`（DOM 赋值，无注入风险，面板事件委托依赖它）；`style` 仅放行无 `url()/expression()` 的值；`img/a` 的 `src/href` 仍走 `safeUrl`。
- 新增 `desktop/tools/WebProbe/`（jsdom）：**31 项全 PASS**，覆盖 `onerror`、`javascript:`、`<script>`、`url()` 样式、`<iframe>`、`<form><input>`、未知标签降级，以及"自有渲染不被误伤"（标题/表格/代码块/复制按钮/列表/引用）与真实 viewer 路径。

**CSP 已落地（W2-7）**：脚本全部外置后 `script-src 'self'` 生效；`style-src` 仍留 `unsafe-inline`，原因见 0.2.10。

### 0.2.3 W2-2 三段式（✅ 代码完成）

`AgentContext.cs` 重写：内部从 `List<string> steps` 变成 `List<Turn>`（`assistant` / `user` 交替），`AddRound(assistantRaw, observations)` 一次写入"模型原话 + 一条携带多个 `<tool_response>` 的 user 消息"。

- `Build()` 不再追加 `"You were re-invoked…"` 催促（原来每条观察后面都跟一句，逼模型草草收尾）；催办只在空轮时由 `AddNudge()` 发一次，并带 `[host]` 前缀。
- 相邻同角色合并：nudge 紧跟 tool_response、或压缩摘要紧跟保留段时，会拼成一条，避免部分网关拒绝连续 `user`。
- `AgentTools.StripThinking()`：回灌的 assistant 原文剥掉 `<think>`、**保留工具块**——否则下一轮模型会以为自己上次没写完。
- 压缩（70% 预算、>8 条）保留最近 3 轮原文，摘要固定带四行：`plan:` / `files changed:` / `calls that failed:` / `blocked by:`；旧的 `[compacted]` 摘要只整体搬运，不被二次折叠。
- `prompts/system.md` 增加 `<tool_response tool=… ok=…>` 的说明：`ok="true"` 表示已经发生、不要重复。

**验收**：`AgentToolsProbe` 47 项全 PASS（新增 14 项：角色序列、任务不被污染、`ok="false"` 标记、空轮、nudge 合并、压缩四要素、无连续同角色）。真实模型的"5 任务 ×3 次成功率"仍需人工在桌面跑。

### 0.2.4 W2-3 权限能力位（✅ 代码完成）

- `ToolPermission.cs`：`HasGrant`（会话 / 永久）、`Remember`、`Revoke`；永久项存 `chat-settings.json` 的 `approvedTools`。
- `AgentTools.RequiresApproval` / `IsSafeCommand`（只读白名单，含管道/重定向一律不放行）。
- `WorkspaceFileService.Authorize` 钩子在 `ExecuteAsync` 最前面；返回非空即拒绝，理由原样交给模型。
- `MainWindow.NeedsConfirmation`：写工作区静默、只读命令静默，其余弹卡；`tool.confirm` ↔ `tool.decision` 走 `TaskCompletionSource`，120 s 超时按拒绝处理，窗口关闭时统一拒绝。
- 前端确认卡（一次/本会话/总是/拒绝）+ 设置页「工具授权」撤销永久授权。
- 结构：`ChatSettings.cs` 从 `ChatSettingsStore.cs` 拆出（纯 POCO），权限类不再依赖 DPAPI。

### 0.2.5 W2-4 会话管理（✅ 代码完成）

**索引** `sessions/index.json` 升到 v2：`{ version, sessions:[{ id, dir, title, createdAt, updatedAt, turns, archived }] }`。

- 旧版是 `{ conversationId: folder }` 的裸映射，`ReadIndexFile` 识别后自动迁移，标题从该目录的 `chat.json` 回填。
- 索引没记录、但磁盘上存在的目录（手工拷入 / 上一版遗留）在启动时被收养；`__workspace__` 这类内部目录永不进列表。
- 目录命名 `yyyy-MM-dd HH-mm-ss-<slug>`，slug 取标题前 8 个合法字符（空格转 `-`，`< > : " / \ | ? *` 与控制字符去掉），重名加 `-2`。
- **改名只改索引与 `chat.json` 的 title，不移动目录**——IDE 或终端可能握着里面的句柄，半移动的目录比旧名字更糟。
- 删除移到 `sessions/.trash/<folder>`；启动时 `PurgeTrash(7 天)` 回收。归档只改索引标记，列表默认隐藏。
- 搜索：先匹配标题与目录名（纯内存），未命中才读 `chat.json` 子串（单文件上限 4 MB）；`turns == 0` 且不在加密库的空会话不返回。

**IPC**：新增 `conversation.rename` / `conversation.archive` / `conversation.search`；回执 `history.search` 带 `requestId`，`conversation.renamed` 更新顶部标题。`history` 载荷增加 `archived` / `turns` / 索引侧 `updatedAt`。

**前端**：左栏搜索框（180 ms 防抖，Enter 立即、Esc 清空）、行内 `⋯` 菜单（重命名 / 归档 / 删除）、行内重命名输入框（Enter 提交、Esc 取消、空名拒绝）、两段式删除确认（第二次点击才发 `conversation.delete`，不用会被 WebView2 静默吞掉的 `confirm()`）、「归档」开关切换显示。迟到的搜索回执按 `requestId` 丢弃。

**验证**：新增 `desktop/tools/SessionProbe`，**48 项全 PASS**——目录命名/slug、改名后目录不动且重启仍是新名、归档隐藏、删除进回收站、7 天清理、孤儿目录收养、旧索引迁移、标题/正文/大小写搜索、50 会话最坏搜索 **9–10 ms**（预算 300 ms）。`WebProbe` 62 项（新增 22 项会话列表交互）、`AgentToolsProbe` 65 项全部通过。

**已知/待办**：点「新建对话」即建目录，未发消息的空会话不进列表，但目录会累积（后续可在首次发送时再落盘）。

### 0.2.6 W2-5 拆分 MainWindow（✅ 代码完成）

`MainWindow.xaml.cs` **3,419 → 628 行**，按 A/B/C 三步一次做完，每步都过 `dotnet build` 与三套探针。全部是 `partial class MainWindow`，私有成员照旧互相可见，没有引入接口或 DI。

| 文件 | 行数 | 内容 |
| --- | --- | --- |
| `MainWindow.xaml.cs` | 628 | 字段、构造函数、窗口生命周期、WebView2 宿主、诊断、`Post`/`Send`/JSON 取值、导出 |
| `ChatPipeline.cs` | 723 | 发送、流式、重试、压缩、`chat.done` 收尾、成本计算 |
| `ToolRuntime.cs` | 140 | 工具审批闸门、确认卡片数据、`tool.decision` 回填 |
| `ProxyBridge.cs` | 536 | 代理配置、节点订阅、sing-box 进程 |
| `SettingsBridge.cs` | 493 | 服务商与模型、设置载荷、本地模型发现 |
| `SessionBridge.cs` | 406 | 加密库、会话索引、打开/重命名/删除/保存 |
| `IpcRouter.cs` | 277 | `CoreWebView_WebMessageReceived` 的完整 switch |
| `IdeBridge.cs` | 129 | 内置 IDE 的启动、打开与消息路由 |
| `WorkspaceBridge.cs` | 94 | 会话工作区切换与附件上传 |
| `AnythingBridge.cs` | 84 | AnythingLLM 生命周期与上传 |

**偏差**：主文件 628 行，低于计划的 800–1,000。原因是 W2-1～W2-4 新增的方法（权限、会话、消毒相关）本来就属于各自桥接文件，没有为了凑行数把它们留在窗口类里。10 个文件里最大的 723 行，仍符合"不拆碎"的原意。

**顺带修掉两个真实故障**（本轮发布时暴露）：

1. `launch-fresh.ps1` 原先是"删光 `publish/current` 再 `Copy-Item`"，复制一旦被中断，留下的就是半残目录——这轮真出现了：`current\web\index.html` 消失、277 → 260 个条目。改为 `robocopy /MIR /XD webview2-profile /XF node.exe`，镜像发布产物但保留 WebView2 配置与随包 node；`$LASTEXITCODE -ge 8` 直接抛错，不再假装成功。
2. 脚本读 `(Get-Process).Path` 判断"这个实例是不是 current 里的"，遇到另一个会话的进程会抛权限异常，在 `$ErrorActionPreference='Stop'` 下整脚本静默退出（无输出、exit 1）。改为 try/catch 包一层：读不到路径就当作"不是我们的"。

**关于"一提交一回归"**：这个工作区没有纳入 git（`git rev-parse` 明确报 not a repository），无法按提交切分。替代做法是每步结束立即 `dotnet build`（0 警告 0 错误）+ 三套探针全绿，再进入下一步；`ChatPipeline`/`ToolRuntime`/`ProxyBridge`/`SettingsBridge`/`SessionBridge`/`IpcRouter` 的边界都在编译期被验证过。

### 0.2.7 许可与合规打包（✅ 代码完成）

二进制里塞了四类外部代码（CLR、WebView2、Node、sing-box），过去发布包里一份许可文本都没有。现在 `desktop\prototype\LICENSE`（AGPL-3.0 全文）与 `licenses\`（13 个文件）随 exe 一起发布。

| 组件 | 版本 | 许可 | 文本来源 |
| --- | --- | --- | --- |
| .NET 运行时 + WindowsDesktop | 8.0.33 | MIT | `~\.nuget\packages\microsoft.netcore.app.runtime.win-x64\8.0.33\LICENSE.TXT` 与其 `THIRD-PARTY-NOTICES.TXT`（68 KB） |
| WebView2 SDK | 1.0.3179.45 | Microsoft 三条款 | NuGet 包内的 `LICENSE.txt` / `NOTICE.txt` |
| Node.js | 22.22.2 | MIT（含捆绑组件） | `~\.workbuddy\binaries\node\versions\22.22.2-6\LICENSE`（148 KB） |
| sing-box（含 `libcronet.dll`） | 1.14.x | GPL-3.0 + 附加条款 | `singbox\LICENSE.txt` + `GPL-3.0.txt` 全文 |
| AnythingLLM | 随源码树 | MIT | `anything-llm-master\LICENSE` |
| Sqlite / SQLitePCLRaw / PdfPig | 8.0.11 / 2.1.6 / 1.7.0 | MIT / Apache-2.0 / Apache-2.0 | `Apache-2.0.txt`，MIT 复用 .NET Foundation 文本 |

要点：

- **文本一律从构建机实际使用的运行时包 / NuGet 缓存取，不手抄**；`README.md` 里留了对应的 `Copy-Item` 命令，升级依赖时照抄即可。
- 主程序 **AGPL-3.0-only**（不带 or-later），csproj 里 `<PackageLicenseExpression>AGPL-3.0-only</PackageLicenseExpression>` 与 `<Copyright>` 同步声明，已确认写进了 exe 的版本资源（`LegalCopyright` 可读）。
- sing-box 以独立进程运行（`Process.Start` + 本地端口），属聚合分发；AGPL-3.0 第 13 条本身也允许与 GPLv3 组合，两者互不改变对方条款。
- `licenses\REFERENCED-PROJECTS.md` 单独登记工作区里**不随包发布**的参考项目（Open WebUI 品牌条款、AnythingLLM、sing-box 源码、VSCodium 站点、skills、leaked-prompts 无许可证）。
- 设置页「通用 → 开源许可」新增入口，走 `app.openLicenses`；目录不存在时回 `app.error` 而不是静默建空目录（`OpenFolder` 会 `CreateDirectory`，这里特意绕开）。

**已知缺口**：`leaked-prompts-main` 上游无许可证，按默认版权规则保留所有权利——只能读，不能进产品。`prompts\` 下的系统提示词是自撰的，与它无关。

### 0.2.8 仓库整理（可直接推 GitHub）

仓库根定在 **`desktop\`**，不是工作区根。原因：根目录是 Open WebUI 源码（Open WebUI License，不是 AGPL，还带品牌条款），连同 `anything-llm-master`、`vscodium.github.io-master`、`leaked-prompts-main` 一起推上去，等于把别人的代码挂在自己的 AGPL 下——法律上不成立，体积上也不可能（3.8 GB 的 `publish\`、87 MB×2 的历史 zip、node_modules、.venv）。

| 项 | 结果 |
| --- | --- |
| 仓库根 | `desktop\`（`prototype\` 应用 + `tools\` 四个探针） |
| 首次纳入 | **87 个文件，`.git` 680 KB**；最大的文件是 `web\index.html`（224 KB） |
| 排除 | `bin/ obj/ publish/ webview2-profile/ node_modules/ *.zip *.bak`、`singbox\sing-box.exe`(82 MB)、`libcronet.dll`(9.5 MB)、`node.exe` |
| `LICENSE` | 移到仓库根（GitHub 才会识别），csproj 用 `<Content Include="..\LICENSE" Link="LICENSE.txt">` 引用同一份，不再有第二份副本 |
| `.gitignore` / `.gitattributes` | 新建；后者只对 `.ps1`/`.bat` 强制 CRLF，其余交给 `text=auto`（全量 CRLF 会产生几十条 warning，也会把无关文件全标脏） |
| `README.md` | 重写。旧版还写着 WinUI 3、"没有编辑文件和执行代码的工具"，与现状完全脱节 |
| 未纳入 | `MainWindow.xaml.cs.bak`（141 KB 陈旧备份，已 ignore，建议删）、两个 87 MB zip |

**已完成（2026-11-22）**：全局身份 `FuSkyCi <xb111201@outlook.com>`、`credential.helper=manager`；首个提交 `a12fb59`，已推送 `https://github.com/MARK-minecraft/OrbytideUI`（public / main / AGPL-3.0）。

### 0.2.9 IPC 契约与统一测试入口（2026-12-03）

**与规划的一处偏差**：原计划把 48 个事件写成 48 个 `record`，再反射生成类型。实际落地为**一张 `IpcMessage` 表**：130 条（63 事件 + 67 命令）名字、方向、载荷字段。理由：现有 `Send`/`Post` 用的是匿名对象，改成 record 要动一百多处调用点；表的做法保留了同样的防漂移能力，而 `IpcProbe` 逐字段比对的严格程度并不比 record 低。代价是类型粒度到"字段名"为止，字段类型仍是 `unknown`，等前端迁 TS 时再补。

| 文件 | 作用 |
| --- | --- |
| `prototype/Ipc/Contracts.cs` | 唯一真源；`Find` / `IsKnown` / `ToWebNames` / `ToHostNames` |
| `prototype/web/ipc.generated.js` | 运行时清单，`window.IPC.isEvent/isCommand/fieldsOf` |
| `prototype/web/ipc.d.ts` | TS 联合类型与载荷 interface |
| `tools/IpcGen` | 两个生成文件的渲染器，`--check` 检测过期 |
| `tools/IpcProbe` | 28 项：四个来源交叉核对，含逐字段比对、拆文件与 CSP 断言 |
| `tools/run-tests.ps1` | 七个步骤统一入口，255 项 / 约 20 秒 |

**探针当场抓到的事**：手写契约时漏了 14 个字段，包括 `chat.delta.requestId`、`agent.tool.output`、`compact.started.beforeTokens`——这些都是真实载荷。回填后全绿。这正是把字段核对放进探针的理由。

**验收**：乱改事件名、给命令加参数、删掉页面处理分支、改完契约不重新生成 → 测试必红。

### 0.2.10 前端拆文件与 CSP（2026-12-03）

**做法**：按原行序把 `index.html` 里的脚本整段搬进 classic script，不改变执行顺序与全局作用域语义——没有引入打包器、ES module 或依赖注入。这样只需改文件位置，不用碰一百多个事件处理器。

| 路径 | 行数 | 内容 |
| --- | --- | --- |
| `web/index.html` | 130 | 骨架、CSP、DOM、按序 `<script src>` |
| `web/js/core.js` | 134 | 状态、消毒白名单、格式化 |
| `web/js/models.js` / `status.js` | 150 / 68 | 模型菜单与斜杠命令 / 流量图 |
| `web/js/panels/settings.js` / `proxy.js` / `history.js` | 376 / 363 / 172 | 三个设置页 |
| `web/js/md.js` | 249 | 离线 Markdown 与代码高亮 |
| `web/js/chat.js` / `chat-messages.js` | 174 / 365 | 模式与轨迹 / 消息、流式与上下文 |
| `web/js/panels/messages.js` + `bridge-work.js` + `bridge.js` | 253 / 209 / 286 | 桥消息按职责拆成三个 switch，主入口按事件集合转发 |
| `web/js/workspace.js` / `knowledge.js` / `input.js` | 99 / 82 / 182 | 附件与 IDE / 知识库 / 输入与快捷键 |
| `web/styles/{base,markdown,status,panels}.css` | 37 / 25 / 56 / 180 | 四段样式 |

**CSP**：`default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https: http:; connect-src 'self'; object-src 'none'; frame-src 'none'; worker-src 'none'; base-uri 'none'; form-action 'none'`。

**偏差**：`style-src` 还是留了 `unsafe-inline`。动态模板里有约 90 处行内 `style`，要彻底去掉得把模板改成 `class` + CSS 变量；那会同时改动消毒白名单与大批模板，风险高于本次拆文件的收益。脚本侧已经完全没有 inline / eval。

**探针配套**：`WebProbe` 现在按 `<script src>` 顺序把外部脚本内联进 jsdom（jsdom 不抓外部资源），并新增 7 项布局/CSP 断言；`IpcProbe` 改为扫描 `web/js/**/*.js` 找 `case`，新增「页面无内联脚本」「CSP 禁止 inline/eval」两项。

### 0.2.11 M3 收尾（2026-12-03）

**W3-1 测试矩阵**：`run-tests.ps1` 七个步骤（IpcGen --check + Ipc + AgentTools + Session + Log + Proxy + Web），**255 项**；`.vscode/tasks.json` 13 个任务（build / publish / deploy / 六个 test / publish-core / installer-check）。

**W3-2 日志中心**：新增 `LogCenter.cs`，`PrototypeLog` 与 `CrashReporter` 都写进 `<dataRoot>\logs`：`app-yyyyMMdd.log` 是运行日志，`launch-<pid>.log` 保留“前任占住日志”时的取证能力，`crash-*.log/.dmp` 同目录。启动时按 7 天轮转，显式 `Prune()` 强制扫描；旧 `<root>\crash` 的报告自动搬入。`app.openLogs` 指向同一个文件夹。`LogProbe` 22 项。

**W3-3 安装器**：`installer/OrbytideUI.iss`（Inno Setup 6.3+）。per-user 安装到 `%LocalAppData%\Programs\OrbytideUI`；`AppMutex=Local\OrbytideUI.Instance` 与单实例互斥量一致，升级时先关旧实例；检测三个 WebView2 注册表位置，缺失则用 `DownloadTemporaryFile` 拉 Evergreen 引导程序静默安装，失败则打开下载页并提示；`[UninstallDelete]` 只清 `webview2-profile`/`logs`/`app-data`，用户数据留在 `%LocalAppData%\OrbytideUI`。`build-installer.ps1 -Check` 可在没有 Inno Setup 的机器上校验结构与已发布产物；本机确实没装 Inno Setup，**未编译 .exe，需真机验证**。

**W3-4 代理栈可选化**：六个源码文件 `git mv` 到 `extensions/proxy/`，csproj 用 `<Compile Include="..\extensions\proxy\*.cs">` 仍参与编译（`ProxyHttp` 被聊天 HTTP 客户端使用）。运行时由 `ProxyExtensions.Available` 检查 `singbox/sing-box.exe`：缺失则不碰系统代理、不启动进程、所有 `proxy.*` 命令回真实 `proxy.state`；页面隐藏网络面板与「代理」入口，直接调用也只弹提示。`publish-core.ps1` 生成不带二进制的核心包：**257.1 MB → 169.8 MB（-34%）**，超过计划要求的 15%。`ProxyProbe` 4 项 + `WebProbe` 新增 7 项 UI 断言。

**与计划的偏差**：计划写"宿主按目录存在与否加载"，实际是**源码仍编译、按二进制存在与否启用**。理由：`ProxyHttp` 是聊天网络层的一部分，运行时动态加载六个类型需要一个插件边界，收益不抵风险；二进制才是体积的大头，去掉它已达成 34% 的目标。

## 0.3 先对齐三个事实（评审里过时的假设）

评审把项目当成 WinUI3 非打包应用，据此提了三类风险。当前代码不是那个形态，需要修正：

| 评审假设 | 实际情况 | 影响 |
| --- | --- | --- |
| WinUI3、`DispatcherQueue`、UI 线程绑定 | 已是 **WPF**（`UseWPF=true`，`Dispatcher`） | 拆分风险比评审估计的低，但仍按三步走 |
| 需要预装 Windows App SDK 运行时 | **自包含发布**（`--self-contained true`），.NET 也打包在内 | 安装器不需要检测 .NET / WinAppSDK |
| 托盘最小化导致窗口唤不醒 | 目前**没有托盘**（无 `NotifyIcon`） | 只需处理"最小化 / 多显示器 / 被其他窗口遮挡" |
| — | **WebView2 运行时仍需递增版**（Win11 自带，Win10 不一定） | 安装器必须检测 + 引导，这条采纳 |

评审里其余意见（`Local\` 命名空间、激活兜底、崩溃兜底进 M1、空气泡边界、拆分目标放宽到 800–1000 行、权限"读放行写确认"、上下文按成功率验收、消毒提前、`--multi` 调试开关、分三次拆）**全部采纳**，已并入下面的工单。

## 1. 全局约定

- **产物**：每个工单结束 `dotnet publish` 到 `publish/fresh-build`，再 `launch-fresh.ps1 -NoLaunch` 生成 `tryNN`；报告里给出路径。
- **tryN 的定位**：仅用于并行验证。M1 完成（W1-1 落地）后，日常只保留 `publish/current`，`tryN` 只在做危险重构时临时启用。
- **分支**：`main` 保持可运行；每个工单一个 `feat/w1-x-*` 分支，合并前必须过第 7 节清单。
- **回滚**：所有新行为走开关（`chat-settings.json` 新增 `features` 节点，当前还没有，W1-1 顺手加上），出问题能关掉，不必回滚代码。
- **禁用**：不再用"复制目录 + 改名 exe"解决任何运行期问题；真遇到文件锁，先查进程与句柄。

## 2. M1 · 可信（6 个工单，约 5.5 人日）

### W1-1 单实例与窗口唤醒（0.5 人日）

**目标**：双击 5 次只有 1 个进程、1 个窗口，且窗口一定浮到前台。

**步骤**

1. `App.xaml.cs`：字段 `Mutex? _instanceMutex;`，在 `OnStartup` 最前面：
   ```csharp
   // Local\ 而不是 Global\：Global 需要 SeCreateGlobalPrivilege，
   // 标准用户在被策略收紧的机器上会直接抛 UnauthorizedAccessException。
   _instanceMutex = new Mutex(true, @"Local\OrbytideUI.Instance", out var isFirst);
   if (!isFirst && !Environment.GetCommandLineArgs().Contains("--multi"))
   {
       InstanceChannel.ActivateFirstInstance();   // 见第 2 步
       Shutdown();
       return;
   }
   ```
2. 新增 `InstanceChannel.cs`：
   - 首实例启动时把 `Environment.ProcessId` 写入 `<dataRoot>/instance.pid`；
   - 首实例后台跑 `NamedPipeServerStream("orbytide-activate", In, 1, Byte, Asynchronous)` 循环，收到任意一行就 `Dispatcher.Invoke(ActivateMainWindow)`；
   - 次实例读 `instance.pid` → `AllowSetForegroundWindow(pid)`（user32）→ 连管道写 `activate` → 退出。
   - 读不到 pid 或连不上管道（首实例已死）→ 直接按正常流程启动（**不要**卡在这儿）。
3. `MainWindow.ActivateFromOtherInstance()`：
   ```csharp
   if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
   Show();
   var hwnd = new WindowInteropHelper(this).Handle;
   SetForegroundWindow(hwnd);              // 主路径
   if (!IsActive) { Topmost = true; Topmost = false; }   // FlashWindowEx 兜底
   ```
   多显示器：不记忆屏幕就调 `SystemParameters.WorkArea` 校正，避免落在已断开的显示器上（启动时若窗口矩形不在任何 `Screen.AllScreens` 内则居中主屏）。
4. `--multi` 跳过互斥，但管道名加 `-<pid>` 后缀，避免互斥体冲突。

**验证**：连点 5 次托盘区无残留；最小化后双击、被全屏窗口遮挡时双击，都能唤起；`--multi` 可开两个实例且各自有窗口。

**回滚**：`features.singleInstance=false` 走旧行为。

### W1-2 崩溃兜底（0.5 人日）

**目标**：任何崩溃都留下可读现场，且不留子进程僵尸。

**步骤**

1. `App.xaml.cs` 已有 `DispatcherUnhandledException` + `AppDomain.UnhandledException`；补齐：
   - `TaskScheduler.UnobservedTaskException`（异步任务吞异常是当前 78 处 `catch` 的盲区）；
   - `DispatcherUnhandledException` 里目前只写日志不设 `Handled`——保持崩溃语义，但先 flush。
2. 新增 `CrashReporter.cs`：
   - 写 `<dataRoot>/crash/crash-<yyyyMMdd-HHmmss>-<pid>.log`：异常链 + 当前 `agentContext.Status()` + 最近 200 行日志 + 会话 id；
   - 调 `ProcessJob.Dispose()`（已有）先杀掉 node / code-server 子进程，再 `Environment.Exit(1)`；
   - 可选 minidump：`features.crashDump=true` 时 P/Invoke `MiniDumpWriteDump`（默认关，避免体积）。
3. 启动时若发现 `crash/` 里有新文件（比上次启动新），首屏顶部提示"上次异常退出，已记录"，并给出"打开日志目录"。

**验证**：手动 `throw` 在 `OnStartup` 与 UI 线程各一次，均生成 crash 文件、`tasklist` 无 node 残留。

### W1-3 启动自检（0.5 人日）

**目标**：权限问题在启动后 1 秒内可见。

**步骤**

1. `Diagnostics.cs`：`ProbeDir(path)` → `{path, writable, error}`，探针 = 建 `$$.probe-<pid>` + 写入 1 字节，**删除失败不算失败**（杀毒短暂占用会误判，这一条已踩过）。
2. 探针矩阵：`dataRoot`、`Desktop`、`Documents`、当前 `workspace`。
3. 组装 `diagnostics.state` 事件（`Send` 一次即可，不轮询）。
4. 前端设置页新增「诊断」块：路径 / 状态 / 错误原因 / 一个「重测」按钮（`diagnostics.run`）。
5. 任一探针失败时：`PrototypeLog` 写一行 `PROBE FAIL <path> <reason>`，并在输入框上方挂一条可关闭的提示条。

**验证**：把 `Desktop` 用 ACL 设成只读，启动后设置页显示 `Desktop ✗ 拒绝访问`，Agent 写桌面得到的仍是结构化错误。

### W1-4 空气泡与重试边界（0.5 人日）

**目标**：不再出现空灰框；重试绝不重复副作用。

**步骤**

1. 后端 `chat.done` 载荷补 `{ rounds, toolCalls, chars }`（现在只有 `requestId`，前端只能瞎猜）。
2. 前端每个助手气泡维护 `dataset.state`：`streaming → tools → done | error | cancelled`。
3. `chat.done` 处理：
   ```
   if (text.trim() === '' && toolCalls === 0 && state !== 'error') {
       移除气泡；若本请求未重试过 → post('chat.retry', { requestId })
   } else if (text.trim() === '' && toolCalls > 0) {
       保留气泡，填一行「工具已执行完，未生成说明」+ 展开轨迹按钮
   }
   ```
4. 后端 `chat.retry`：只允许一次（`ChatPipeline` 记 `retriedRequests` 集合），且**仅当该请求没有任何工具调用成功**时执行 —— 有副作用就绝不自动重试。
5. 流式中断（`chat.cancelled`）与 `chat.error` 一律不动气泡。

**验证**：断开网络 → 一次重试后给错误卡；让模型调一个工具后立刻断流 → 气泡保留并提示"工具已执行"，日志里没有第二次命令执行。

### W1-5 上下文预算（0.5 人日）

**目标**：预算不再靠"字符数×4"拍脑袋，缺失元数据时也不显示裸数字。

**步骤**

1. 新增 `TokenBudget.cs`：
   ```csharp
   // CJK 1 字≈1 token，其余≈4 字符 1 token；比统一 /4 误差从 3 倍降到 ~20%。
   public static int Estimate(string text) => cjkCount * 1 + (text.Length - cjkCount) / 4 + 1;
   ```
2. `maxInputTokens <= 0` → `FallbackContextTokens = 32_768`，并置 `budgetEstimated = true`。
3. `AgentContext` 的预算单位从"字符"改为"token"（`budget` 字段语义变更，`CharCount` → `TokenCount`），压缩阈值 = 预算 × 0.7。
4. `bootstrap` / `model.selected` 事件带 `{ maxInputTokens, budgetEstimated }`；前端胶囊：有真值显示 `上下文 42%`，估算值显示 `上下文 ~27%（估算）`。

**验证**：切到没有元数据的模型，胶囊显示"估算"；同一段中英混排文本，`Estimate` 与真实 usage 误差 < 25%。

### W1-6 成本显示（0.5 人日）

**目标**：`$0` 只在真的免费时出现。

**步骤**

1. `CalculateCost` 旁边加 `bool TryPrice(model, out inPrice, out outPrice)`；`chat.usage` 增 `priced`。
2. 前端 `fmtCost(v, priced, isLocal)`：`isLocal → 本机`，`!priced → 未定价`，`0 → $0`。
3. 元数据同步后自动重算（监听 `catalog.synced`）。

**验证**：用未定价模型发一句 → 显示"未定价"；同步 LiteLLM 后同一句显示金额。

**M1 退出演示**（一条脚本走完）：双击 3 次只留 1 窗口 → 设置页诊断四项全绿 → 断开网络发一句看错误卡 → 恢复后发一句看用量与金额 → 关闭后 `tasklist` 无残留。

## 3. M2 · 像 Agent（7 个工单，约 13 人日）

顺序：**W2-1 消毒（安全底座，提前）→ W2-2 上下文 → W2-3 权限 → W2-4 会话 → W2-5 拆分 A/B/C → W2-6 IPC 契约 → W2-7 前端拆文件**。

### W2-1 Markdown 消毒（✅ 代码完成，落地见 0.2.2）

**现状**：`renderMarkdown` 直出 HTML，`innerHTML` 36 处；模型输出等于可执行内容，而壳能读文件、调工具 → 这是当前最高危的一条。

**步骤**

1. `web/sanitize.js`：用 `DOMParser` 解析后用白名单重建 DOM：
   - 允许标签：`p br strong em del code pre blockquote ul ol li h1-h5 table thead tbody tr th td hr a img span div`；
   - 允许属性：`href`（仅 http/https/mailto）、`src`（仅 http/https/`data:image/`）、`class`、`title`、`colspan/rowspan`；
   - 丢弃：`script style iframe object embed form input link meta svg math`、所有 `on*`、`javascript:`。
2. `renderMarkdown` 出口统一 `sanitize(html)`；所有 `innerHTML =` 收敛到 `mount(el, html)` 一个函数。
3. 第二阶段（W2-7）：✅ 已给 `index.html` 加 CSP（`script-src 'self'`），内联脚本全部搬出；`style-src` 的 `unsafe-inline` 暂留（见 0.2.10）。
4. 回归用例：`<img src=x onerror=alert(1)>`、`<a href="javascript:...">`、`<svg onload>`、`<scr<script>ipt>` 嵌套。

**验收**：四个用例都不执行、不渲染；正常 Markdown（表格/代码/嵌套列表）与改造前**逐像素无差**。

### W2-2 AgentContext 三段式（✅ 代码完成，落地见 0.2.3）

**现状**：`Build()` 产出 `system + user(task) + N×user("[tool step N] …")`，模型看不到自己上一轮说了什么。

**步骤**

1. 数据结构：`AddRound(string assistantText, IReadOnlyList<ToolRun> runs)`；`ToolRun = (name, argsJson, ok, output)`。
2. `Build()` 产出标准交替序列：
   ```
   system(systemPrompt)
   user(task)
   assistant(<原始调用文本>)            ← 模型自己发的那段，逐字保留
   user(<tool_response>[结果…]</tool_response>)
   assistant(…)
   user(<tool_response>…</tool_response>)
   ```
   角色用 `assistant` + `user`（文本协议没有 tool_call id，用 `tool` 角色会被部分网关拒绝）。
3. 压缩：预算 70% 触发 → 保留「第一轮计划文本（≤300 字）+ 最近 4 轮原文 + 早期步骤摘要」，摘要里必须带"已改文件 / 已失败操作 / 当前阻塞"三项。
4. 观测文本保持英文（已在上一轮完成）。

**验收（两条都要）**

- `desktop/tools/ContextProbe`：构造 20 轮，断言消息角色序列正确、无连续两条 `user`、token 估算下降 ≥30%；
- 5 个标准任务（单文件改 / 多文件改 / 构建失败自修 / grep 定位 / 桌面建文件）改造前后**成功率不下降**，每个任务跑 3 次取命中率。

**落地情况（2026-11-22）**

- 第 1、2、4 条已完成，第 3 条按"计划 + 已改文件 + 失败调用 + 当前阻塞"实现（比原稿多一项 `blocked by`）。
- 验收第 1 条并入 `desktop/tools/AgentToolsProbe`（不另建 `ContextProbe` 工程）：新增 14 项断言，含角色序列、空轮、催办合并、压缩三要素、无连续同角色。当前 47 项全 PASS。
- 验收第 2 条**未做**：需要真实模型跑 5 个任务 ×3 次，沙箱内无法完成；下次你在桌面验证时按这条清单跑一遍即可。

### W2-3 权限能力位（✅ 代码完成，落地见 0.2.4）

**设计**：权限 = 能力 × 范围 × 记忆。

| 能力 | 默认 | 说明 |
| --- | --- | --- |
| 读工作区 | 允许，静默 | — |
| 读用户目录（桌面/文档/下载） | 允许，静默 | 采纳评审建议：读不打扰 |
| 写工作区 | 允许，静默 | — |
| 写用户目录 | **每次确认** | 可"本次会话"或"永久信任" |
| 终端：安全命令 | 允许，静默 | `dir type where findstr cd echo git status npm --version dotnet --info` 等白名单前缀 |
| 终端：其他 | **每次确认** | 展示完整命令，可"仅本次" |
| 终端：破坏性 | 直接拒绝 | 现有黑名单保留，作为兜底而非唯一防线 |

**步骤**

1. `ToolPermissions.cs`：`Grant { capability, scope, mode(once|session|always), expiresAt }`，存 `<dataRoot>/permissions.json`。
2. `WorkspaceFileService` 在 `Resolve()` 之后、执行之前调 `permissions.Check(capability, path)`；返回 `NeedConfirm` 时抛 `ToolConfirmRequired`。
3. 宿主侧：`tool.confirm { id, tool, args, reason, options }` → 等 `tool.confirm.result`（`TaskCompletionSource`，120 s 超时 = 拒绝）。
4. 前端：确认卡显示"要写入 `C:\Users\xb111\Desktop\readme.md`"，三个按钮：仅本次 / 本次会话 / 永久信任（+ 拒绝）。
5. 设置页「权限」块：四个能力当前状态 + 一键撤销全部永久授权。

**验收**：默认写桌面弹卡；选"永久"后不再弹；`permissions.json` 删除后回到默认；白名单命令不弹卡（`dir` 静默，`del` 弹卡）。

**落地情况（2026-11-22）**

- 第 2 条改为在 `WorkspaceFileService.ExecuteAsync` 最前面挂 `Authorize` 委托（`ToolPermission` 不依赖 DPAPI，可 headless 测）。
- 第 3 条：`tool.confirm` / `tool.decision`，`TaskCompletionSource` + 120 s 超时（超时=拒绝），流式不阻塞 UI。
- 第 4 条：卡片四个按钮（一次 / 本会话 / 总是 / 拒绝），生成中也不打断流式。
- 第 5 条：设置页「工具授权」列出永久授权并可撤销；总开关仍读 `features.permissionConfirm`（默认开，改 JSON 可关）。
- **偏差**：授权列表存在 `chat-settings.json` 的 `approvedTools`，未单开 `permissions.json`（同一份 DPAPI 体系，少一个文件与一套读写）。因此"删除文件回默认"对应"清空 `approvedTools`"，探针已覆盖。
- 判定按设计分三档：写工作区静默、只读命令静默（`dir` / `git status` / `dotnet build` 等，含 `& | > < ;` 一律不算安全）、写用户目录与其它命令弹卡；破坏性命令仍由原有黑名单直接拒绝。
- 顺手把 `ChatSettings` / `ProviderConnection` / `ModelConnection` 从 `ChatSettingsStore.cs` 拆到 `ChatSettings.cs`（纯 POCO），让权限与上下文能在探针里编译。
- 探针 65 项全 PASS（新增 15 项：默认无授权、按工具记忆、重启保持、撤销、只读/链式/破坏性命令分类、工作区内外判定、拒绝不落盘）。

### W2-4 会话管理（✅ 代码完成，落地见 0.2.5）

**步骤**

1. `SessionStore` 索引 `sessions/index.json`：`{ id, dir, title, createdAt, updatedAt, turns, archived }`。
2. 目录命名 `yyyy-MM-dd HH-mm-ss-<slug>`（slug 取标题前 8 个安全字符）；改名只改索引 + `chat.json` 里的 title，**不移动目录**（IDE 可能占着句柄）。
3. 删除 → `sessions/.trash/<id>`，7 天后清理；归档 → 索引标记，列表默认隐藏。
4. 搜索：索引 + `chat.json` 子串扫描（>200 会话时再上倒排）。
5. 前端左栏：搜索框 + 行内「⋯」（重命名 / 归档 / 删除），删除二次确认。

**验收**：50 条历史下搜索 < 300 ms；删除后 `history` 库与目录同时消失；改名后重启仍是新名字。

### W2-5 拆分 MainWindow（三步，4 人日）（✅ 代码完成，落地见 0.2.6）

**目标**：2,951 → **800–1,000 行**（采纳评审：不追 400 行，避免拆碎）。

- **A（1.5 人日）**：`ChatPipeline.cs`（发送/流式/重试/完成/压缩）+ `ToolRuntime.cs`（工具解析、执行、轨迹事件）。MainWindow ≈ 1,900 行。
- **B（1.5 人日）**：`IdeBridge` / `AnythingBridge` / `ProxyBridge` / `WorkspaceBridge`。MainWindow ≈ 1,200 行。
- **C（1 人日）**：`IpcRouter` + `SettingsBridge` + 历史/会话桥。MainWindow ≈ 800–1,000 行，只剩窗口生命周期、WebView2 宿主、`SaveFileDialog`。

**约束**：每步先加 `IpcRouter` 的 handler 注册，再删旧 `switch` 分支；**一步一提交、一提交一回归**，任何一步回归不过就停在上一状态。

**验收**：`MainWindow.xaml.cs` 行数达标；`dotnet build` 时间不增；第 7 节清单全过。

### W2-6 IPC 契约（✅ 代码完成，落地见 0.2.9）

1. `Ipc/Contracts.cs`：一张表列出 **63 个 host→web 事件 + 67 个 web→host 命令**，名称、方向、载荷字段。没有为每个消息建一个 `record`——见 0.2.9 的偏差说明。
2. `desktop/tools/IpcGen`：链接同一份 `Contracts.cs`，生成 `web/ipc.generated.js`（运行时名称/字段清单）与 `web/ipc.d.ts`（TS 类型）；`--check` 检测过期。
3. 前端开发期：`handleMessage` 的 `default` 用生成的清单区分"宿主发了未声明的名字"与"页面没接住已声明的名字"，仅 `?debug=1` 告警；`ipc.error` 一律 `console.warn` 并带命令名。
4. 后端未知 `type` → `Send("ipc.error", new { type, message })` 并写日志，不再是笼统的 `error`。

**验收**：改字段 / 加参数 / 打错事件名 → `IpcProbe` 失败；未知事件有回执。`run-tests.ps1` 255 项全 PASS。

### W2-7 前端拆文件（✅ 代码完成，落地见 0.2.10）

`web/index.html` 3,491 行 → 130 行骨架 + 14 个 classic script + 4 个样式表；同时落 CSP。

**验收**：每个 JS/CSS 文件 < 500 行（最大 `panels/settings.js` 376 行）；`script-src 'self'` 无 `unsafe-inline`/`unsafe-eval`；`WebProbe` 按同序在 jsdom 里跑真实脚本，255 项全 PASS。

## 4. M3 · 能长（4 个工单，约 9 人日）

| 工单 | 步骤要点 | 验收 |
| --- | --- | --- |
| W3-1 测试矩阵（2d，✅ 落地见 0.2.11） | `desktop/tools/run-tests.ps1` 统一 7 个步骤 / 255 项；`.vscode/tasks.json` 13 个任务 | 一条命令全绿，失败输出差异 |
| W3-2 日志中心（1d，✅ 落地见 0.2.11） | `LogCenter` 统一 `<dataRoot>/logs`，7 天轮转，崩溃同目录；设置页「打开日志目录」 | 用户只需发一个文件夹 |
| W3-3 安装器（3d，✅ 脚本落地见 0.2.11） | `installer/OrbytideUI.iss`：per-user 固定路径、`AppMutex`、WebView2 检测 + Evergreen 引导、卸载清 profile；本机无 Inno Setup，无法编译 | 干净 Win10 虚拟机装完即用（待真机） |
| W3-4 代理栈剥离（3d，✅ 落地见 0.2.11） | 六个代理源码 → `extensions/proxy`；按 `sing-box.exe` 是否存在决定是否加载；无组件时隐藏入口、命令回真实状态 | 核心包 257→170 MB（**-34%**），无组件零报错 |

## 5. 里程碑验收脚本

| 里程碑 | 演示（手工走一遍，5 分钟） |
| --- | --- |
| M1 | 双击 3 次→1 窗口；诊断四项全绿；断网发问→错误卡；恢复→用量与金额；关窗→无残留进程 |
| M2 | Agent 改 3 个文件跑测试；写桌面弹一次确认后永久信任；左栏搜到 3 天前的对话并改名；模型输出恶意 HTML 不执行 |
| M3 | 干净虚拟机安装→启动→装代理组件→卸载无残留 |

## 6. 风险登记

| 风险 | 概率 | 影响 | 缓解 | 预警信号 |
| --- | --- | --- | --- | --- |
| 拆分引入线程 bug（WPF `Dispatcher` 跨线程） | 中 | 高 | 三步拆分；每步 `Dispatcher.CheckAccess()` 审计；`Send()` 统一走 `Post()` | 随机 `InvalidOperationException: 调用线程无法访问` |
| 权限确认打扰过多 | 中 | 中 | 读默认放行；白名单命令；提供永久授权 | 单任务弹卡 > 3 次 |
| 三段式反被网关拒绝（部分兼容层不认连续 assistant） | 中 | 中 | 保留 `features.legacyContext` 回退开关 | 400/422 报错集中在 `messages` |
| 消毒误伤正常 Markdown | 中 | 低 | 白名单 + 逐像素回归 | 表格/代码块渲染异常 |
| WebView2 profile 体积膨胀 | 高 | 低 | 启动时按 200 MB 上限清理缓存目录 | 目录 > 1 GB |
| Inno 安装被 SmartScreen 拦 | 高 | 中 | 签名（如有证书）+ 文档说明 | 用户反馈"打不开" |

## 7. 回归清单（每工单必过）

1. 双击新副本 → 单进程、单窗口；最小化后双击能唤起；
2. 对话模式问「你是谁」→ 不出现第三方产品名；
3. Agent 模式「把 readme.md 第一行改成 # Hello」→ 先读后写，卡片给出 `path:line`；
4. 「在桌面新建 x.txt」→ 有授权时落盘，无授权时弹确认卡（而非英文异常）；
5. 长回答 → 无 `<tool_call>` 残留、Markdown 正常、可折叠；
6. 设置 → 保存 → 重启 → 服务商与密钥仍在；
7. `launch-*.log` 无 `Unhandled exception`，`tasklist` 无 node/code-server 残留。

## 8. 排期与决策

| 阶段 | 工单 | 人日 |
| --- | --- | --- |
| M1 | W1-1 … W1-6 | 3.0（并行 2 人 → 2 天） |
| M2 | W2-1 … W2-7 | 13.0 |
| M3 | W3-1 … W3-4 | 9.0 |

**已按评审采纳并落进工单的决策**：单实例 + 固定安装路径、`--multi` 调试开关、默认只写工作区（读放行）、永久授权、拆分三步、拆分目标 800–1,000 行、消毒提前到 M2 首位、崩溃兜底进 M1、上下文按成功率验收。

**已拍板**：`launch-fresh.ps1` 已改为固定 `publish/current` + 覆盖（`-Fresh` 保留 `tryN` 旧模式），见 0.1 节第 1 条。
