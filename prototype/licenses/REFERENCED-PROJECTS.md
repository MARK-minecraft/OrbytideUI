# 工作区里的参考项目

这些目录与 `desktop\` 平级，**不随 exe 发布**，只是构建与移植时的参考源码。它们各自带着自己的许可证文件，因此本目录只做索引，不重复拷贝全文。

AnythingLLM 是唯一的例外，并且已经从"参考"变成"内置组件"：它的 server 与 collector 源码现在放在仓库的 `services\anythingllm\`（版本 1.20.0，含本地补丁清单），随发行物一起提供，运行时不再依赖外层的 `anything-llm-master\`。因此它的 MIT 全文放在 `anythingllm/LICENSE`，来源与补丁记录在 `services\anythingllm\UPSTREAM.json`。

| 目录 | 是什么 | 许可证 | 上游许可文件 |
| --- | --- | --- | --- |
| 仓库根（`backend\`、`src\`、`static\` …） | Open WebUI，本工作区的底座 | Open WebUI License（BSD-3 派生 + 品牌条款），历史提交另按 MIT / BSD-3 分级 | `scripts\windows-portable\dist\LICENSE`、`LICENSE_HISTORY`、`LICENSE_NOTICE` |
| `anything-llm-master\` | AnythingLLM 1.20.0 原始快照，仅用于比对与重新内置（运行时不读它） | MIT（Mintplex Labs Inc.） | `anything-llm-master\LICENSE` |
| `sing-box-testing\` | sing-box 源码，用于比对节点与规则 | GPL-3.0（含附加条款） | `sing-box-testing\LICENSE` |
| `vscodium.github.io-master\` | VSCodium 官网静态站，内置 IDE 页面的版式参考 | MIT（Tim O'Brien / t413 模板） | `vscodium.github.io-master\LICENSE.txt` |
| `skills-main\` | Emil Kowalski 的 skills 合集，技能协议的写法参考 | MIT | `skills-main\LICENSE` |
| `leaked-prompts-main\` | 各家产品的提示词集合，仅作研究参考 | 上游未附许可证，只有 `DISCLAIMER.md` 免责说明 | — |

## 使用注意

- **Open WebUI 的品牌条款**：Open WebUI License 允许修改与再分发，但限制使用其名称与标识暗示官方背书。本程序换了名字与界面，不存在该问题；但不要把 Open WebUI 的 logo 或 "Open WebUI" 字样放进发行物。
- **leaked-prompts-main 没有许可证**：在默认版权规则下，没有许可证等于保留所有权利。里面的提示词只能读，不要复制进产品、不要随包分发。`prompts\` 下的系统提示词是自行撰写的，与它无关。
- **sing-box 是 GPL 组件**：随包分发的 `sing-box.exe` 必须带上 GPL-3.0 全文与上游版权声明，见 `licenses\sing-box\` 与 `licenses\GPL-3.0.txt`。修改源码后必须按 GPL 提供修改后的源码。
- **AnythingLLM**：MIT 只要求保留版权与许可声明，无传染性。但仍需随包附上 `licenses\anythingllm\LICENSE`，因为它的代码以明文形式存在于用户磁盘上。
