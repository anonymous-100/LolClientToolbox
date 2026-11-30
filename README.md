# LOL 客户端工具箱（插件版）

英雄联盟客户端的本地小工具集。**插件架构**：宿主只负责界面和客户端连接，功能全部是
`plugins/` 目录下的插件 —— 加功能不用改宿主，单插件失效不影响其他。

## 运行中热插拔（2026-11-25 起）

**工具箱不用重启、不用重新编译，就能加/换/删插件。**

| 操作 | 做法 | 效果 |
|---|---|---|
| 新增 | 把 `plugins/<id>/` 整个拷进去 | 1–3 秒后卡片自动出现 |
| 更新 | 覆盖同名 dll / 依赖 | 自动校验新版本 → 停旧 → 装新；新版本坏了继续跑旧的 |
| 停用 | 主界面底部「插件」→ 停用 | 立即卸载；重新勾选立即装回 |
| 删除 | 删掉插件目录 | 自动卸载并回收程序集 |

实现是「双 AssemblyLoadContext」：契约/BCL/WinRT 住默认上下文，每个插件每一代住一个
可回收 ALC；dll 用内存流加载，所以运行中可以覆盖。卸载后会做弱引用校验，
回收不掉的插件会在管理窗标成「僵尸」并写明排查方向。

- 设计与踩坑：`docs/热插拔/02-设计.md`
- 验收数据：`docs/热插拔/04-验收报告.md`
- 插件作者必读：`插件开发手册.md` 的「一·五、热插拔」与 `Stop()` 规范

当前功能（10 个插件；其中 `watchvideo` 是纯服务插件、不画卡，`clock` 是热插拔 demo，所以实际显示 9 张卡）：

- **恢复窗口大小** —— 窗口尺寸异常时自动修，也可点左侧立即修
- **队伍阵营** —— BP 阶段判断我方在下方（蓝方）还是上方（红方）；选人会话一出现就出结果，不等锁定英雄
- **查询战绩** —— 查自己或「最近一起玩过的人」的近 20 局；点选一局，下方显示当局所有人 10 个人的完整计分板
- **跳过卡结算** —— 结算卡住时自动跳过（三判据：5 秒事件驱动快判 / 单阶段 15 秒 / 集合级 45 秒）
- **热重载客户端** —— 界面卡死点它
- **接收对局** —— 匹配成功弹出确认框时自动点接受
- **看视频（自动）** —— 对局中死亡自动切到视频、复活自动切回，不用按任何键。
  **整张卡片就是一个开关**：点卡片（或右侧小轨道）= 开 / 关，没有「只触发一次」的按钮；
  关掉会写进设置，重启后仍然是关的。
  数据源是官方 Live Client Data API（`respawnTimer`，在 `allPlayers[]` 里 ——
  网上教程写的 activePlayer.respawnTimer 是错的，实测不存在）；接口取不到时退
  「死亡灰屏 + OCR 倒计时」。只负责判断，切窗口/暂停/静音都由切窗插件执行
  （两插件经契约 `IVideoSwitcher` 协作），详见其 `说明.md`
- **看视频 · 切窗** —— 没有界面也没有热键，只给「看视频（自动）」提供切窗口 / 暂停视频 /
  静音游戏的能力。**不需要管理员权限**：切回游戏不是去抢游戏前台（游戏提权运行时
  普通权限进程抢不到 —— UIPI），而是把视频窗口**最小化**，Windows 自动把焦点交给
  全屏游戏；视频进度、页面都保留
  - 2026-10-25 按用户要求移除手动入口（Ctrl+F8 热键 + 卡片）：切出去看视频手动按一次没有意义
  - 退出程序时如果还停在视频模式，会自动把游戏声音放开（不会留下一个哑着的游戏）
- **弹窗守护** —— 对局中有窗口盖住游戏画面时立刻最小化；手动切出会暂停守护，
  停留够久则加入本局临时白名单（看视频不误伤）。只管主屏，只处理局中新增的覆盖窗口。
  详见其 `说明.md`

> 窗口修复/卡结算/热重载/接收对局从旧单文件版（`E:\games\LOL客户端`，止步 v22）迁移而来；
> 「查询战绩」「看视频」是本仓库原生的新功能。卡片区是两列/三列网格，长按卡片可拖到任意格子；
> 插件增删后网格会自动重排（`CardOrder` 里残留的已卸载 id 会被静默跳过）。

## 源码与产物分离

仓库里**只放源码和文档**，任何 exe/dll/设置/日志都不提交。产物统一收在 `build/` 一个目录下：

| 目录 | 内容 | 进仓库 |
|---|---|---|
| `src/` `*.md` `*.sln` | 源码、文档、解决方案 | ✅ |
| `AGENTS.md` | AI agent 工作约定（行为契约，随仓库走） | ✅ |
| `build/dev/` | 开发迭代产物：唯一运行实例，随便改随便删 | ❌ |
| `build/dist/` | 发布产物：只放验证过的版本（exe + `plugins/`） | ❌ |
| `build/staging/<id>/` | 单插件编译暂存（dll + plugin.json + 说明.md） | ❌ |
| `build/hotplug-v2-sync/` | 热插拔主仓同步补丁（过程件，供主仓落地用） | ❌ |
| `agent-work/` | 构想稿 + 过程件：需求评估、开发单、交接、方案、走读 html | ❌ |
| `tools/probe/` `tools/build-plugin/` `tools/release.ps1` `tools/build-plugin.ps1` | 正式基建：发布前探针、单插件装配（.NET 版 / PS 版）、整包发布 | ✅ |
| `tools/`（其余） | 本地调试脚本（端点探针、模拟按键、**热插拔验收脚本**） | ❌ |
| `tests/` | 一次性验收夹具（热插拔 V1/V2），复跑验收时才需要 | ❌ |
| `.work/` | 临时工作区：调试残留、失败轮次、就绪产物（见下） | ❌ 本地 exclude |

```bash
# 开发迭代：发布到 build/dev 然后直接跑（唯一运行实例）
dotnet publish src/LolClientToolbox/LolClientToolbox.csproj -c Release -o build/dev
build/dev/LOLToolbox.exe

# 出发布版：验证通过后用 release.ps1 写 build/dist（只放能用的版本，方便整包发给别人）
```

### 临时文件与插件装配（详见 AGENTS.md）

调试脚本、失败产物、中间 dll 一律进 `.work/tasks/<插件>/<任务id>/`，按
`drafts/`（草稿）· `intermediate/t01/ t02/`（失败轮次，递增不覆盖）·
`ready/`（验证通过）三态分流；`.work/` 由 `.git/info/exclude` 本地忽略，
git 看不见但 AI 读写正常。**不要**把带 `plugin.json` 的调试目录拷进
`plugins/`——宿主会自动加载。

新插件装配走脚本（剔 Contracts、保 WinRT、补清单、按 TFM 取、带 probe 门禁）：

```bash
dotnet run --project tools/build-plugin -- -PluginId deathwatch   # 首选，不依赖 PowerShell
powershell -ExecutionPolicy Bypass -File tools\build-plugin.ps1 -PluginId deathwatch   # 等价，PS 版
# 默认装配到 build/dev/plugins；别的目标用 -Target <plugins目录>
```

## 运行

需要 **.NET 9 桌面运行时（x64）**，客户端开着。一般不需要管理员；
只有「看视频」的切回游戏需要（见上）。

```bash
dotnet build -c Release
dotnet publish src/LolClientToolbox/LolClientToolbox.csproj -c Release -o build/dev
# 插件已在仓库里，发布后自动带上；直接运行：
build/dev/LOLToolbox.exe
```

底部「插件：N 个已加载」显示加载了几个；明细看同目录 `采样日志.txt`。

## 插件开发

见 [插件开发手册.md](插件开发手册.md)：契约、生命周期、plugin.json  schema、
打包放置、故障隔离约定、红线、自测方法。参考实现：`src/Plugins/MatchHistoryPlugin/`（原生）、
`src/Plugins/WindowFixPlugin/` 等四个（旧版迁移）。

## 目录

```
src/
├─ LolClientToolbox/            宿主（纯外壳）
├─ LolClientToolbox.Contracts/  插件契约（含插件间协作接口 IVideoSwitcher）
└─ Plugins/
   ├─ WindowFixPlugin/          恢复窗口大小（旧版迁移）
   ├─ SidePlugin/               队伍阵营（原生，2026-11-29）
   ├─ MatchHistoryPlugin/       查询战绩（原生）
   ├─ EogSkipPlugin/            跳过卡结算（旧版迁移）
   ├─ PopupGuardPlugin/         弹窗守护（原生）
   ├─ ReloadPlugin/             热重载客户端（旧版迁移）
   ├─ AcceptPlugin/             接收对局（旧版迁移）
   ├─ WatchVideoPlugin/         看视频·切窗（纯服务，无界面无热键）
   ├─ DeathWatchPlugin/         看视频·自动（有卡片，整张卡＝开关）
   └─ ClockPlugin/              会话时钟（热插拔 demo）
tools/probe/                    测试基建：发布前必跑的探针（进仓库）
tools/release.ps1               发布脚本（进仓库）
tools/（其余）                  本地调试脚本（gitignore）
```

## 开发流程（五阶段门禁）

每次新功能按 `agent-work/模板-新功能.md` 填一张开发单，五个阶段依次推进，**门禁不满足不进下一步**：

| 阶段 | 产出 | 门禁 |
|---|---|---|
| 需求 | 写进 TODO，含**可观测的验收标准** | 没有验收标准 → 不进设计 |
| 设计 | 数据来源 / 失败模式 / 红线检查（端点先真机实测） | 要读内存或注入 → 直接否决 |
| 开发 | 插件目录（代码 + plugin.json + 说明.md） | `dotnet build -c Release` 有警告 → 先清干净 |
| 测试 | 三层证据：探针 → selftest → 真机 | 真机未实测 → 不进 dist |
| 发布 | `build/dist/` + tag（+ GitHub Release） | 用户未确认 → 不写 build/dist |

**测试基建**（发布前必跑，7 项检查一次出结果，全过退出码 0）：

```bash
dotnet run --project tools/probe          # 默认找 build/dev/plugins，也可传目录参数
python tools/probe/make_fixture.py        # 对局中重抓 Live 接口夹具（人名已脱敏）
```

覆盖：Live 接口解析（含「认出自己」）/ 插件依赖解析（隔离 ALC 复刻宿主规则）/
SMTC 媒体会话 / 游戏音频会话 / 自动收尾四组合 / OCR 数字识别 / GDI 抓屏。
**探针全过 ≠ 真机没问题** —— 切窗口、真死亡这些物理行为仍要对局验证。

**发布**（一条命令）：

```powershell
powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Version 0.3.0              # 出 build/dist + tag
powershell -ExecutionPolicy Bypass -File tools\release.ps1 -OutDir build/dev -NoTag    # 开发迭代包
```

自动完成：编译（有警告直接中止）→ publish → 装配插件（含 WinRT 依赖、剔除 Contracts、
选最新 TFM 目录）→ 清理发布包（剔除设置/日志/pdb）→ 离屏自测 → tag → zip
（`-Upload` 再发 GitHub Release）。**门禁不在脚本里**：进 dist 仍是「用户确认过」这一条。

## 自测（不弹窗）

```bash
build/dist/LOLToolbox.exe --selftest <png>                    # 主窗口离屏自渲染
build/dist/LOLToolbox.exe --selftest-settings <png默认> <png展开>  # 设置窗离屏自渲染 + 控件清单入日志
```

截图存盘后自动退出；设置窗的验证还会把每一行 schema 的「标签 + 控件类型 + 当前值」
写进 `采样日志.txt`（搜「自测·设置行」），比肉眼核对截图可靠。

## 技术备注

- 凭据通过 `NtQueryInformationProcess`（class 60）从 `LeagueClientUx.exe` 命令行读取，
  普通权限即可（国服客户端不写 lockfile）；LCU 是 Riot 非官方接口，个人自用（合规分析见上节）。
- 宿主仍是 framework-dependent 单文件 exe；插件在 `plugins/<id>/` 下动态加载
  （自定义 `AssemblyLoadContext`，Contracts 复用宿主持有的那一份保证类型同一性）。
- 窗口修复算法参考开源项目 `LeagueTavern/fix-lcu-window`（MIT），已内联为 WindowFixPlugin。

## 合规与风险（2026-10-23 查证）

**结论：个人自用不违法，合规上落在 Riot 明确容忍的区间。**

- **法律上**：连自己机器上的客户端、用客户端自己的凭据、读自己账号的数据——
  没有未授权访问，是用户协议问题，不是刑事问题。
- **Riot 政策上**：官方支持页《Third Party Applications》把「追踪你自己的数据」
  列为第三方应用的正当用途；被禁止的是提供可度量优势、**替你执行操作**、
  暴露被故意隐藏的信息。本插件只读、赛后、无自动操作，三样都不碰。
- **实际执行上**：同类工具（Blitz / op.gg / Porofessor）运行多年；Riot 的打击对象是
  脚本与外挂。2025-2026 年 Riot 关闭第三方读游戏内存、把大家赶向官方 API，
  LCU 是客户端自带本地接口，属于「官方机制」那一侧。

两条义务（不是风险）：

1. **分发必须报备**：Riot 开发者门户要求使用 League Client API 的产品注册。
   个人自用不注册是业界普遍做法；要发给别人用，先去门户建应用报备。
2. **政策会变**：Riot 明言 policies will inevitably change over time，
   以开发者门户 General Policies 为准，别以旧教程为准。

## 许可

[MIT](LICENSE)

## 仓库与发布流程

- 仓库：<https://github.com/anonymous-100/LolClientToolbox>（`main` 分支＝可用源码）
- 分支策略：改动直接提交 `main`（单人项目，不折腾 PR）
- 提交前必须：`dotnet build -c Release` 零错误零警告
- **产物纪律**：
  - `build/dev/` 放**开发迭代**构建（未验证，随便覆盖；唯一运行实例）
  - `build/dist/` 放**已验证**构建（用户确认"没问题"之后才写入）
  - 两者都不进仓库；发布包走 GitHub Releases 附件
- 新增/修改功能时：同步更新该插件的 `plugins/<id>/说明.md`（右键可看的就是它）

### 当前状态（2026-10-25，已归档）

7 个插件、6 张卡（切窗插件没有卡片）。「看视频（自动）」已真机跑通（死亡切出、复活切回都
成功写进日志）。同日按用户反馈做了三项修整：

1. **开关真正能关**：卡片左半边和右侧轨道接的是**同一个开关**，并且写回 `settings.json`
   （以前 `AutoToggled` 根本没接线 —— 轨道点了什么也不发生，所以「自动看视频关不掉」）
2. **移除手动看视频**：Ctrl+F8 热键和那张卡都删了，切窗插件退化成纯服务
3. **退出收尾**：退出时若还停在视频模式，自动恢复游戏声音；退出日志新增
   「客户端语言快照」（只读 `GET /riotclient/region-locale`），用来排查
   「关掉工具箱后客户端语言掉了」这类反馈

技术上当日修掉一个隐性大坑：多个插件各自带 WinRT 投影时，第二份初始化会
炸（进程级全局单例），宿主已改为预载共享运行时。

### 当前状态（2026-10-28，已归档）

**卡片区改成桌面式网格**（改了五版才定，用户已验收）：长按卡片 400ms 拖动，落到指定格子；
格子数自动（铺满时补一行空格当留白 + 拖动落点），也可以手填列/行；
网格**只在拖动时显示**，常态一片干净。设置窗新增三个部分：

- **功能 · 启用 / 关闭**：列所有插件（含不画卡片的纯服务插件），关掉 = 启动不加载
- **卡片区布局**：列 / 行的「自动」用胶囊开关，右边实时显示「自动 · 2 列」
- **运行日志 · 显示行数**：默认 4 行，1–20

已知问题：主窗无边框且尺寸写死，**没法缩放**，卡片和日志都要多行时会挤 → 见 TODO `W1`。

## 文档索引

| 文档 | 用途 |
|---|---|
| [AGENTS.md](AGENTS.md) | **AI agent 先看这个**：临时文件三态、插件 promote 门禁、git 提交纪律 |
| [TODO.md](TODO.md) | 待办清单（P0/P1/P2 + 已否决项及理由） |
| [API手册.md](API手册.md) | **挖新功能先看这个**：LCU / Live 两套接口的能力地图、可写端点、候选功能评价 |
| [插件开发手册.md](插件开发手册.md) | 写插件的契约与约定（含「加功能要不要动宿主」判据） |
| agent-work/交接文档.md | 过程文档：上一次交接快照（2026-10-24） |
| agent-work/需求评估.md | 过程文档：各功能可行性结论与实测证据 |
| agent-work/模板-新功能.md | 过程文档：开新功能时复制填的开发单（五阶段门禁） |

> `agent-work/` 下的构想/过程文档不进 git，路径以实际文件为准。
> `docs/热插拔/00~05` 是热插拔 v2 正式交付文档（进 git）；`docs/research/*.md` 是调研过程结论（agent 工作件性质）。
> 历史产物归档在仓库外 `E:\games\_archive\20261125\copy-repo\`（原 `.dev-archive-20261113/` 与 `publish/`，只移不删）。
