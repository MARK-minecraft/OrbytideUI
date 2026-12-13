# 许可证与第三方声明

本目录随 `OrbytideUI.exe` 一起发布，位于安装目录下的 `licenses\`。它回答两个问题：这份程序本身按什么条款授权，以及它运行时用到的每一个外部组件各自按什么条款授权。

## 本程序

OrbytideUI 以 **GNU Affero 通用公共许可证第 3 版（AGPL-3.0）** 发布——指 2007 年 11 月 19 日的第 3 版，**不带「或更新版本」条款**（SPDX：`AGPL-3.0-only`，`OrbytideUI.csproj` 里的 `<PackageLicenseExpression>` 是同一声明）。

- 全文：`licenses/AGPL-3.0.txt`，发布根目录的 `LICENSE.txt` 是同一份文本（`cmp` 校验一致）。
- 修改与再分发须保留版权声明，并以同一许可证提供对应源码。
- 若把本程序（或其修改版）作为网络服务提供给他人使用，须按第 13 条向这些用户提供对应源码。
- 想改成允许后续版本时，把本段、`LICENSE` 与 csproj 的表达式同时换成 `AGPL-3.0-or-later`；三处必须一起改。

## 对应源码（第 13 条）

AGPL 的核心义务是「拿到二进制的人也能拿到源码」。分发这个 exe 时，请把本仓库（至少 `desktop\prototype` 整个目录，含 `web\`、`prompts\`）一并提供，或在发行说明里给出可长期访问的地址。若将来把修改版做成网络服务，则必须在该服务里向使用者提供同样的源码获取方式——这一点是 AGPL 与 GPL 的唯一实质差别，别漏。

## 随包分发的组件

| 组件 | 版本 | 许可证 | 文本 |
| --- | --- | --- | --- |
| .NET 运行时（CoreCLR） | 8.0.33 | MIT | `dotnet-runtime/LICENSE.txt` |
| .NET 运行时第三方声明 | 8.0.33 | 各库原许可 | `dotnet-runtime/THIRD-PARTY-NOTICES.txt` |
| Windows 桌面运行时（WPF） | 8.0.33 | MIT | `dotnet-runtime/WindowsDesktop-LICENSE.txt` |
| WebView2 SDK（`Microsoft.Web.WebView2.*.dll`） | 1.0.3179.45 | Microsoft 三条款式许可 | `webview2/LICENSE.txt`、`webview2/NOTICE.txt` |
| Node.js（`node.exe`） | 22.23.4 | MIT（含其捆绑组件声明） | `node/LICENSE` |
| sing-box（`singbox\sing-box.exe`、`libcronet.dll`） | 1.14.x | GPL-3.0 及附加条款 | `sing-box/LICENSE.txt`、`GPL-3.0.txt` |
| AnythingLLM 无头引擎（`services\anythingllm\server`、`collector`） | 1.20.0（源码内置） | MIT | `anythingllm/LICENSE` |
| DeepSeek Harness 会话与流式模型（**逐语义移植**，见 `docs\anythingllm-native\SESSION_LOG.md`） | `@deepseek-ai/dsh@0.2.2-rc.5` | MIT | `deepseek-harness-LICENSE.txt` |
| Microsoft.Data.Sqlite | 8.0.11 | MIT | `dotnet-runtime/LICENSE.txt`（同为 .NET Foundation 版权行） |
| SQLitePCLRaw（`e_sqlite3`） | 2.1.6 | Apache-2.0 | `Apache-2.0.txt` |
| UglyToad.PdfPig | 1.7.0-custom-5 | Apache-2.0 | `Apache-2.0.txt` |
| SQLite 引擎本体 | 3.x | 公有领域 | — |

WebView2 **运行时** 是系统组件，由 Evergreen 安装器维护，不随本包分发，因此这里只放 SDK 与运行时接口的许可文本。`libcronet.dll` 由 sing-box 发布包提供，按 sing-box 的条款一并分发。

## 与 GPL 组件共存

sing-box 以**独立进程**方式启动（`Process.Start` 拉起 `sing-box.exe`，通过本地端口通信），与主程序之间不是链接关系，属于聚合分发而非衍生作品。AGPL-3.0 第 13 条本身也允许与 GPLv3 作品组合。因此：

- 主程序按 AGPL-3.0 授权，sing-box 仍按 GPL-3.0 授权，二者互不改变对方的条款。
- 分发 `sing-box.exe` 时必须附上 GPL-3.0 全文与上游版权声明，且不得修改二进制后隐去来源。本包分发的是未修改的官方构建。
- 若将来修改 sing-box 源码，须按其 GPL-3.0 提供修改后的源码。

## 更新与校验

许可证文本是从构建机上**实际使用的**运行时包与 NuGet 缓存里取的，不是手抄：

```powershell
# CLR / 桌面运行时（版本号随 <RuntimeFrameworkVersion> 变动）
$nuget = "$env:USERPROFILE\.nuget\packages"
Copy-Item "$nuget\microsoft.netcore.app.runtime.win-x64\8.0.33\LICENSE.TXT" licenses\dotnet-runtime\LICENSE.txt
Copy-Item "$nuget\microsoft.netcore.app.runtime.win-x64\8.0.33\THIRD-PARTY-NOTICES.TXT" licenses\dotnet-runtime\THIRD-PARTY-NOTICES.txt
Copy-Item "$nuget\microsoft.windowsdesktop.app.runtime.win-x64\8.0.33\LICENSE" licenses\dotnet-runtime\WindowsDesktop-LICENSE.txt

# WebView2 SDK
Copy-Item "$nuget\microsoft.web.webview2\1.0.3179.45\LICENSE.txt" licenses\webview2\LICENSE.txt
Copy-Item "$nuget\microsoft.web.webview2\1.0.3179.45\NOTICE.txt" licenses\webview2\NOTICE.txt

# Node.js（版本须与随包的 node.exe 一致）
Copy-Item "$env:USERPROFILE\.workbuddy\binaries\node\versions\22.23.4-6\LICENSE" licenses\node\LICENSE
```

`OrbytideUI.csproj` 把 `licenses\**` 与根目录 `LICENSE` 复制到发布目录（后者改名为 `LICENSE.txt`）。升级任何依赖后请检查上表版本号是否仍然对得上——版本号写在文本旁边的表格里，不写进代码。

## 界面参考：DeepSeek Harness（MIT）

`licenses\deepseek-harness-LICENSE.txt` 是 `deepseek-ai/deepseek-harness`（MIT，Copyright (c) 2026 DeepSeek）的许可全文，从上游 `LICENSE` 原样取回。

本程序**没有复制它的源码**：那是一个 Electron/TypeScript 应用，整体并入会再引入一套 WebView2 与主题。被采用的是公开可见的**信息组织方式**——「通用设置」的分组与命名、轨迹页按轮次列出系统/用户/上下文/助手/工具的写法。实现全部是本仓库的 C# 与 JS（`prototype/Trajectory.cs`、`web/js/chat.js` 的轨迹渲染）。

25 阶段起，会话日志、surface 推导与计时流（`prototype\Session\` 六个文件）是按 MIT 许可
**逐语义移植**的 DeepSeek Harness 源码：事件词汇表、连号契约、`assistant-stream.ts` 的压缩规则、
截断修复与「未知必填事件整份拒绝」都来自上游。TypeScript 与 C# 类型系统不同，所以不是文本粘帖，
但来源与条款必须写明：每个移植文件头都有来源路径与许可指引，`deepseek-harness-LICENSE.txt` 是上游
MIT 全文。上游一行代码没有随包分发（运行时是 npm 上的构建产物，不装进安装目录）。

## 还缺什么

- 发行包里的 `prompts\` 是提示词数据，不涉及第三方版权。
- 如果将来引入新的 NuGet 依赖或再捆一个可执行文件，请在上表补一行，并把它的许可文本放进本目录。
- 工作区里那些**不随包发布**的参考项目，单独列在 `REFERENCED-PROJECTS.md`。
