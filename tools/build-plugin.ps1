# 单插件装配脚本 — 把 ready/ 里验证通过的插件 dll 装配成宿主可加载的目录
#
# 用法（仓库根目录）：
#   powershell -ExecutionPolicy Bypass -File tools\build-plugin.ps1 -PluginId deathwatch
#   powershell -ExecutionPolicy Bypass -File tools\build-plugin.ps1 -PluginId deathwatch -Target build/dist/plugins
#
# 输入：就绪的插件 dll（默认从 .work/tasks/<PluginId>/ready/ 取，
#       也可用 -SourceDir 直接指定 bin/Release/<TFM>/ 目录）
# 输出：<Target>/<PluginId>/  （Target 默认 build/dev/plugins）
#
# 固化的规则（2026-11-24 副本沙盒实测）：
#   ① 剔 LolClientToolbox.Contracts.dll（宿主已有一份，重复会类型冲突）
#   ② 保留 WinRT dll（Microsoft.Windows.SDK.NET.dll / WinRT.Runtime.dll）——
#      实测缺 WinRT 时插件能加载、纯逻辑能跑，但 OCR 静默失效。必须带。
#   ③ 补 plugin.json + 说明.md（csproj 不自动拷）
#   ④ 按 csproj 声明的 TFM 取产物（不按 mtime 盲挑，插件 TFM 混杂）
#   ⑤ 不覆盖目标已有的 settings.json 和 plugin.json 的 enabled（保留用户设置）
#   ⑥ 装配后自动跑 probe 门禁（依赖解析 + WinRT 相关项全过才算成功）

param(
    [Parameter(Mandatory = $true)]
    [string]$PluginId,
    # 目标 plugins 根目录。默认 build/dev/plugins（唯一运行实例）
    [string]$Target = "build/dev/plugins",
    # 就绪产物来源目录。缺省自动从 .work/tasks/<PluginId>/ready 或源码 bin/Release/<TFM> 找
    [string]$SourceDir = "",
    # 跳过 probe 门禁（仅在明确知道风险时用）
    [switch]$NoProbe
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

function Step($msg) { Write-Host "`n== $msg" -ForegroundColor Cyan }
function Ok($msg)   { Write-Host "  ✓ $msg" -ForegroundColor Green }
function Die($msg)  { Write-Host "  ✕ $msg" -ForegroundColor Red; exit 1 }

# ---------- 1. 定位源码工程与 TFM ----------
Step "定位插件 $PluginId"
$projDir = Join-Path $repo "src\Plugins\$PluginId"
if (-not (Test-Path $projDir)) {
    # PluginId 可能是 plugin.json 里的 id（小写，如 deathwatch），源码目录却是 DeathWatchPlugin
    $projDir = Get-ChildItem (Join-Path $repo "src\Plugins") -Directory | Where-Object {
        $mf = Join-Path $_.FullName "plugin.json"
        (Test-Path $mf) -and ((Get-Content $mf -Raw -Encoding UTF8 | ConvertFrom-Json).id -eq $PluginId)
    } | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $projDir -or -not (Test-Path $projDir)) { Die "找不到插件 $PluginId 的源码目录（src/Plugins 下）" }
Ok "源码目录：$projDir"

$csproj = Get-ChildItem $projDir -Filter "*.csproj" | Select-Object -First 1
if (-not $csproj) { Die "$PluginId 没有 .csproj" }
$projectXml = [xml](Get-Content $csproj.FullName -Raw -Encoding UTF8)
# PropertyGroup 可能是数组（条件编译），逐个节点取第一个非空 TargetFramework，
# 别用 .PropertyGroup.TargetFramework 的点链式——数组时会取错。
$tfm = $null
foreach ($pg in $projectXml.Project.PropertyGroup) {
    if ($pg.TargetFramework) { $tfm = $pg.TargetFramework; break }
}
$releaseBin = Join-Path $projDir "bin\Release\$tfm"
if (-not $tfm) { Die "读不到 $($csproj.Name) 的 TargetFramework" }
Ok "TFM：$tfm"

# ---------- 2. 确定就绪产物来源 ----------
Step "确定就绪产物"
$src = $SourceDir
if (-not $src) {
    # ready/ 有两种布局：旧约定 .work/tasks/<插件>/ready/（一层），
    # 现行约定 .work/tasks/<插件>/<任务id>/ready/（两层，AGENTS.md 三态）。
    # 递归找本插件全部 ready 目录，取 LastWriteTime 最新的——别静默回退陈旧产物。
    $readyDirs = Get-ChildItem (Join-Path $repo ".work\tasks\$PluginId") -Recurse -Directory -Filter "ready" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending
    if ($readyDirs) {
        $src = $readyDirs[0].FullName
        if ($readyDirs.Count -gt 1) {
            Write-Host "  ！发现 $($readyDirs.Count) 个 ready 目录，已取最新：$src"
            Write-Host "    其余：$($readyDirs[1..($readyDirs.Count-1)].FullName -join ' ; ')"
        }
    }
    else {
        $src = Join-Path $projDir "bin\Release\$tfm"
        Write-Host "  ！.work/tasks/$PluginId 下没有 ready/ —— 回退用源码编译输出（可能是未经三态验证的产物）"
        Write-Host "    推荐流程：把验证过的 dll 放进 .work/tasks/$PluginId/<任务id>/ready/ 再跑本脚本"
    }
}
if (-not (Test-Path $src)) { Die "找不到就绪产物目录：$src（先编译，或传 -SourceDir）" }
$mainDll = Get-ChildItem $src -Filter "*.dll" | Where-Object {
    $_.Name -ne "LolClientToolbox.Contracts.dll" -and
    $_.Name -ne "Microsoft.Windows.SDK.NET.dll" -and
    $_.Name -ne "WinRT.Runtime.dll"
}
if (-not $mainDll) { Die "$src 里没有插件 dll" }
Ok "来源：$src（主 dll：$($mainDll[0].Name)）"

# ---------- 3. 装配 ----------
# Target 支持相对仓库的路径（build/dev/plugins）或绝对路径（运行实例的 plugins 目录）。
# PS 5.1 的 Join-Path 只吃两个参数，不能用三参数形式。
if ([System.IO.Path]::IsPathRooted($Target)) { $targetRoot = $Target }
else { $targetRoot = Join-Path $repo $Target }
Step "装配到 $targetRoot\$PluginId"
$dst = Join-Path $targetRoot $PluginId
New-Item $dst -ItemType Directory -Force | Out-Null

# WinRT 优先从源码编译输出拿（ready/ 瘦身版没有它）
foreach ($shared in @("Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll")) {
    $inSrc = Join-Path $src $shared
    $inBin = Join-Path $releaseBin $shared
    if (Test-Path $inSrc) { Copy-Item $inSrc $dst -Force }
    elseif (Test-Path $inBin) { Copy-Item $inBin $dst -Force }
    else {
        # 纯逻辑插件（不用 OCR 等 WinRT 功能）可以不带：宿主 PreloadSharedRuntime 会递归扫
        # pluginsRoot，任一插件带一份就预载进默认上下文供所有 ALC 复用。
        # 只有目标 pluginsRoot 里一份都没有时才拦（那时缺了会静默失效，见 AGENTS.md）。
        $have = Get-ChildItem $targetRoot -Recurse -Filter $shared -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($have) {
            Write-Host "  ○ 缺共享运行时 $shared —— 本插件不带（目标 plugins/ 已有共享份：$($have.Directory.Name)，宿主会预载）"
        }
        else {
            Die "缺共享运行时 $shared —— 源码 bin 和目标 plugins/ 里都没有；先在源码 bin/Release/$tfm 里编译出它，别省"
        }
    }
}

# 拷主 dll（就绪产物里的全部非契约/非运行时 dll）
foreach ($dll in $mainDll) { Copy-Item $dll.FullName $dst -Force }
Remove-Item (Join-Path $dst "LolClientToolbox.Contracts.dll") -Force -ErrorAction SilentlyContinue

# plugin.json：目标已有则保留 enabled，其余覆盖
$mfSrc = Join-Path $projDir "plugin.json"
if (-not (Test-Path $mfSrc)) { Die "$PluginId 缺 plugin.json" }
$mfDst = Join-Path $dst "plugin.json"
if (Test-Path $mfDst) {
    # 目标已有清单：先拷新的，再把旧的 enabled 值替换回去。
    # 不整文件 ConvertTo-Json 重写——那会抹掉 plugin.json 的 // 注释和排版、
    # 把中文 note 转成 \uXXXX。只正则替换 "enabled": true/false 这一处。
    $oldText = Get-Content $mfDst -Raw -Encoding UTF8
    $m = [regex]::Match($oldText, '"enabled"\s*:\s*(true|false)')
    Copy-Item $mfSrc $dst -Force
    if ($m.Success) {
        $newText = Get-Content $mfDst -Raw -Encoding UTF8
        $newText = [regex]::Replace($newText, '"enabled"\s*:\s*(true|false)', '"enabled": ' + $m.Groups[1].Value)
        [System.IO.File]::WriteAllText($mfDst, $newText, (New-Object System.Text.UTF8Encoding $false))
        Ok "保留目标已有的 enabled=$($m.Groups[1].Value)"
    }
} else {
    Copy-Item $mfSrc $dst -Force
}
# 说明.md
$docSrc = Join-Path $projDir "说明.md"
if (Test-Path $docSrc) { Copy-Item $docSrc $dst -Force }
# settings.json 绝不覆盖
if (Test-Path (Join-Path $dst "settings.json")) { Ok "保留目标已有的 settings.json（未覆盖）" }
$dllCount = (Get-ChildItem $dst -Filter *.dll | Measure-Object).Count
Ok "装配完成：$dllCount 个 dll"

# ---------- 4. probe 门禁 ----------
if (-not $NoProbe) {
    Step "probe 门禁（复刻宿主加载规则）"
    $pluginsRoot = $targetRoot
    $probe = Join-Path $repo "tools\probe"
    Push-Location $repo
    try {
        # PS 5.1 默认按 OEM 码页解 dotnet 的 UTF-8 输出，中文会乱码 → 显式设 UTF-8。
        # EAP=Continue：dotnet 往 stderr 写的诊断信息不该被当成 terminating error。
        $oldEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $out = (& dotnet run --project $probe -- $pluginsRoot 2>&1 | Out-String)
        $code = $LASTEXITCODE
        $ErrorActionPreference = $oldEap
        Write-Host $out
        # 判据：依赖解析项必须过（这是装配完整性）；OCR/GDI 若目标插件不是 deathwatch
        # 则跳过。probe 汇总退出码含 SMTC/音频等"需要 watchvideo 才过"的项，
        # 单插件装配时不能单看退出码，故以关键项为准。
        if ($out -notmatch "插件依赖解析.*全部可实例化") {
            Die "probe 依赖解析未通过 —— 检查 WinRT / Contracts / dll 是否齐（exit=$code）"
        }
        if ($out -match "Could not load|加载失败|共享运行时.*预载失败") {
            Die "probe 报出加载错误 —— 别 promote（exit=$code）"
        }
        Ok "依赖解析通过（probe exit=$code；其余项依目标插件是否齐全而定）"
    } finally { Pop-Location }
}

Step "完成"
Write-Host "  目标：$dst"
Write-Host "  下一步：目标已在运行实例的 plugins/ 根下（v2 热插拔，1~3 秒自动加载，无需重启）；"
Write-Host "          验证可跑 --plugin-audit（重载/卸载审计）或看 采样日志.txt 的「已加载 N 个功能插件」。"
