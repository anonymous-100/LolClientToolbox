# AGENTS.md — 给所有 AI agent 的工作约定

本文件是行为契约，随仓库进 git。每次会话开始先读它，按此执行，不要每次重新解释规则。

## 临时文件（最高频的坑）

- **所有**临时脚本、日志、dump、截图、失败产物、中间 dll，一律写进 `.work/tasks/<插件>/<任务id>/`，**禁止写在仓库根目录**。
- `.work/` 已被 `.git/info/exclude` 本地忽略：git 看不见它，但文件系统里可见、AI 能读写。不要把它加进共享的 `.gitignore`（那是全项目规则）。
- 三态分流，职责固定：
  - `drafts/` — 草稿、一次性脚本、说明
  - `intermediate/t01/ t02/ …` — 失败/带 bug/失效的轮次，**按轮次递增、绝不原地覆盖**
  - `ready/` — 验证通过的产物，等待晋升
  - `REVIEW.md` — 任务结束时写：跑了什么测试、改了哪些文件、哪些 scratch 待删、哪些待晋升
- 轮次留证只存 3 样：插件自己的 dll（约 30KB）+ 现象记录 + plugin.json 快照。**不要**把 24.8MB 的 `Microsoft.Windows.SDK.NET.dll` 等 WinRT 运行时塞进轮次目录。

## 未完成任务发现（会话中断恢复机制）

- **REVIEW.md 缺失 = 任务未完成**。每次会话开始，若上次的任务可能中断，扫一遍
  `.work/tasks/*/*/` 里没有 REVIEW.md 的任务目录，向用户报告后接续或按用户指示处置。
- `.work/` 顶层的非 tasks 目录（`alc-tmp/`、`trash/`、`backup-*` 等）是历次任务的本地
  辅助产物：`trash/` 是隔离区（清任务时移入，不直接删），`backup-*` 是操作前快照——
  都不进 git，生命周期与所属任务相同，任务彻底收尾后可整目录移入 trash/。
- 历史归档在仓库外：`E:\games\_archive\20261125\copy-repo\`（原 `.dev-archive-20261113/`
  与 `publish/`，2026-11-25 只移不删）。找旧产物先去这里。

## 插件晋升（promote）— 别让带 bug 的 dll 混进正式区

- **红线**：带 `plugin.json` 的调试目录**永不**拷进 `build/dev/plugins/` 或 `build/dist/plugins/`。宿主会扫描该目录下每个含 plugin.json 的子目录并自动加载——调试版一旦进去，运行中的工具箱会**1~3 秒内立刻跑起带 bug 的代码**（v2 热插拔，连重启都不用）。
- 唯一出口：`ready/` → 装配脚本直接装到 `<目标plugins目录>/<id>/`（默认 `build/dev/plugins`）；**装完自动生效，不用重启**（v2 热插拔）。脚本已含 probe 门禁。
  两个等价入口，规则一模一样（改规则要两边同步）：
  - `dotnet run --project tools/build-plugin -- -PluginId <id>` —— **首选**，不依赖 PowerShell（2026-12-01 补的 .NET 版）
  - `powershell -ExecutionPolicy Bypass -File tools\build-plugin.ps1 -PluginId <id>` —— 需要 PS 时用；本机 PS 通道时好时坏
  - 出发布版可改用 `-Target build/dist/plugins`；`build/staging/<id>/` 是手册里规划的可选暂存位，脚本当前不自动写那里，别以为它会。
- 装配必须**包含 WinRT dll**（`Microsoft.Windows.SDK.NET.dll` + `WinRT.Runtime.dll`）。实测：缺 WinRT 时插件能加载、纯逻辑能跑，但 WinRT 功能（OCR）静默失效——别以为"能加载就是好的"。
- **每次 promote 前必跑门禁**：`dotnet run --project tools/probe -- <目标plugins目录>`，确认"插件依赖解析"和 WinRT 相关项（OCR/GDI）全过。probe 复刻宿主加载规则。
- 装配另需守住：剔 `LolClientToolbox.Contracts.dll`（宿主已有一份，重复会类型冲突）、不覆盖目标已有的 `settings.json`/`plugin.json` 的 enabled、按 csproj 的 TFM 取产物（别按 mtime 盲挑）、补 `plugin.json` + `说明.md`。

## git 提交纪律

- 只本地 commit，**绝不 push**——push 必须用户明确点头。
- 每次 commit 前 `git status --short`，核对"该进的进了、不该进的没冒出来"。
- 新增忽略路径后用 `git check-ignore -v <路径>` 确认生效。
- 能按目录整块 ignore 就别列单文件（历史教训：`代码结构说明.html` 曾因漏写"书"字没被忽略）。

## 收尾

- 清理只清**自己这次任务建的文件**；不碰用户的文件、不碰正式代码和原始数据。
- 优先移出归档，不直接删除。
- `.work/` 纳入目录/文件核对清单——换工作区或新会话别漏了它。
