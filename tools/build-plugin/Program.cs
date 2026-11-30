using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BuildPlugin;

/// <summary>
/// 单插件装配脚本（.NET 版，2026-12-01）—— 复刻 <c>tools/build-plugin.ps1</c> 的全部规则，
/// 不用 PowerShell。背景：这台机器上 PowerShell 通道时好时坏（Windows PowerShell 5.1 工具输出异常、
/// 从 Bash 调 powershell 被安全策略拦、wmic 被禁），装配这种关键路径不该卡在它上面。
///
/// 固化的规则与 .ps1 完全一致（任何一条改了都要两边同步，直到 .ps1 退休）：
///   ① 剔 LolClientToolbox.Contracts.dll（宿主已有一份，重复会类型冲突）
///   ② 保留 WinRT 两 dll（Microsoft.Windows.SDK.NET.dll / WinRT.Runtime.dll）——
///      缺了插件能加载、纯逻辑能跑，但 OCR 等 WinRT 功能会静默失效
///   ③ 补 plugin.json + 说明.md（csproj 不自动拷），并保留目标已有的 enabled 值
///   ④ 按 csproj 声明的 TFM 取产物（不按 mtime 盲挑，插件 TFM 混杂）
///   ⑤ 绝不覆盖目标已有的 settings.json
///   ⑥ 装配后跑 probe 门禁：以「插件依赖解析…全部可实例化」这一行为准，
///      不看 probe 总退出码（单插件装配时 SMTC/音频等项天然不过）
///
/// 用法（仓库根目录）：
///   dotnet run --project tools/build-plugin -- -PluginId side
///   dotnet run --project tools/build-plugin -- -PluginId side -Target build/dist/plugins
///   dotnet run --project tools/build-plugin -- -PluginId side -SourceDir src/Plugins/SidePlugin/bin/Release/net9.0
///   dotnet run --project tools/build-plugin -- -PluginId side -NoProbe
/// </summary>
internal static class Program
{
    private static readonly string[] WinRtShared = { "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll" };
    private const string ContractsDll = "LolClientToolbox.Contracts.dll";

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var opt = Options.Parse(args);
            if (opt.Help) { PrintHelp(); return 0; }
            if (string.IsNullOrWhiteSpace(opt.PluginId)) { Die("必须指定 -PluginId <插件 id>"); return 1; }
            return Run(opt) ? 0 : 1;
        }
        catch (Exception ex)
        {
            Die("脚本自身异常：" + ex.Message);
            return 1;
        }
    }

    private static bool Run(Options opt)
    {
        var repo = FindRepoRoot();
        var pluginId = opt.PluginId!.Trim();

        // ---------- 1. 定位源码工程与 TFM ----------
        Step($"定位插件 {pluginId}");
        var projDir = ResolveProjectDir(repo, pluginId);
        if (projDir is null) return Die($"找不到插件 {pluginId} 的源码目录（src/Plugins 下）");
        Ok("源码目录：" + projDir);

        var csproj = Directory.GetFiles(projDir, "*.csproj").FirstOrDefault();
        if (csproj is null) return Die($"{pluginId} 没有 .csproj");
        var tfm = ReadTargetFramework(csproj);
        if (string.IsNullOrWhiteSpace(tfm)) return Die($"读不到 {Path.GetFileName(csproj)} 的 TargetFramework");
        Ok("TFM：" + tfm);

        // ---------- 2. 确定就绪产物 ----------
        Step("确定就绪产物");
        var releaseBin = Path.Combine(projDir, "bin", "Release", tfm!);
        var src = opt.SourceDir;

        if (string.IsNullOrWhiteSpace(src))
        {
            var taskRoot = Path.Combine(repo, ".work", "tasks", pluginId);
            var readyDirs = Directory.Exists(taskRoot)
                ? Directory.GetDirectories(taskRoot, "ready", SearchOption.AllDirectories)
                    .OrderByDescending(Directory.GetLastWriteTime)
                    .ToArray()
                : Array.Empty<string>();

            if (readyDirs.Length > 0)
            {
                src = readyDirs[0];
                if (readyDirs.Length > 1)
                {
                    Warn($"发现 {readyDirs.Length} 个 ready 目录，已取最新：{src}");
                    Warn("其余：" + string.Join(" ; ", readyDirs.Skip(1)));
                }
            }
            else
            {
                src = releaseBin;
                Warn($".work/tasks/{pluginId} 下没有 ready/ —— 回退用源码编译输出（可能是未经三态验证的产物）");
                Warn($"推荐流程：把验证过的 dll 放进 .work/tasks/{pluginId}/<任务id>/ready/ 再跑本工具");
            }
        }

        if (!Directory.Exists(src)) return Die($"找不到就绪产物目录：{src}（先编译，或用 -SourceDir 指定）");

        var mainDlls = Directory.GetFiles(src, "*.dll")
            .Where(f => !IsSharedOrContract(Path.GetFileName(f)))
            .ToArray();
        if (mainDlls.Length == 0) return Die($"{src} 里没有插件 dll");
        Ok($"来源：{src}（主 dll：{Path.GetFileName(mainDlls[0])}）");

        // ---------- 3. 装配 ----------
        var targetRoot = Path.GetFullPath(Path.IsPathRooted(opt.Target)
            ? opt.Target!
            : Path.Combine(repo, opt.Target!));
        Step($"装配到 {Path.Combine(targetRoot, pluginId)}");
        var dst = Path.Combine(targetRoot, pluginId);
        Directory.CreateDirectory(dst);

        // WinRT 优先从源码编译输出拿（ready/ 瘦身版没有它）
        foreach (var shared in WinRtShared)
        {
            var inSrc = Path.Combine(src, shared);
            var inBin = Path.Combine(releaseBin, shared);
            if (File.Exists(inSrc)) File.Copy(inSrc, Path.Combine(dst, shared), true);
            else if (File.Exists(inBin)) File.Copy(inBin, Path.Combine(dst, shared), true);
            else
            {
                // 纯逻辑插件可以不带：宿主 PreloadSharedRuntime 会递归扫 pluginsRoot，
                // 任一插件带一份就预载进默认上下文供所有 ALC 复用。
                var have = Directory.Exists(targetRoot)
                    ? Directory.GetFiles(targetRoot, shared, SearchOption.AllDirectories).FirstOrDefault()
                    : null;
                if (have is not null) Info($"缺共享运行时 {shared} —— 本插件不带（目标 plugins/ 已有：{Path.GetFileName(Path.GetDirectoryName(have))}）");
                else return Die($"缺共享运行时 {shared} —— 源码 bin 和目标 plugins/ 里都没有；先在源码 bin/Release/{tfm} 里编译出它，别省");
            }
        }

        foreach (var dll in mainDlls) File.Copy(dll, Path.Combine(dst, Path.GetFileName(dll)), true);
        var staleContracts = Path.Combine(dst, ContractsDll);
        if (File.Exists(staleContracts)) File.Delete(staleContracts);

        // plugin.json：目标已有则保留 enabled，其余覆盖（不整文件重写，免得抹掉注释和排版）
        var mfSrc = Path.Combine(projDir, "plugin.json");
        if (!File.Exists(mfSrc)) return Die($"{pluginId} 缺 plugin.json");
        var mfDst = Path.Combine(dst, "plugin.json");
        string? keepEnabled = null;
        if (File.Exists(mfDst))
        {
            var m = Regex.Match(File.ReadAllText(mfDst, Encoding.UTF8), "\"enabled\"\\s*:\\s*(true|false)");
            if (m.Success) keepEnabled = m.Groups[1].Value;
        }
        File.Copy(mfSrc, mfDst, true);
        if (keepEnabled is not null)
        {
            var text = File.ReadAllText(mfDst, Encoding.UTF8);
            text = Regex.Replace(text, "\"enabled\"\\s*:\\s*(true|false)", "\"enabled\": " + keepEnabled);
            File.WriteAllText(mfDst, text, new UTF8Encoding(false));
            Ok($"保留目标已有的 enabled={keepEnabled}");
        }

        var docSrc = Path.Combine(projDir, "说明.md");
        if (File.Exists(docSrc)) File.Copy(docSrc, Path.Combine(dst, "说明.md"), true);

        // settings.json 绝不覆盖 —— 上面本来就没碰它，这里只报一句让日志可查
        if (File.Exists(Path.Combine(dst, "settings.json")))
            Ok("保留目标已有的 settings.json（未覆盖）");

        var dllCount = Directory.GetFiles(dst, "*.dll").Length;
        Ok($"装配完成：{dllCount} 个 dll");

        // ---------- 4. probe 门禁 ----------
        if (!opt.NoProbe)
        {
            Step("probe 门禁（复刻宿主加载规则）");
            var (code, output) = RunProbe(repo, targetRoot);
            Console.WriteLine(output);

            if (!Regex.IsMatch(output, "插件依赖解析.*全部可实例化"))
                return Die($"probe 依赖解析未通过 —— 检查 WinRT / Contracts / dll 是否齐（exit={code}）");
            if (Regex.IsMatch(output, "Could not load|加载失败|共享运行时.*预载失败"))
                return Die($"probe 报出加载错误 —— 别 promote（exit={code}）");
            Ok($"依赖解析通过（probe exit={code}；其余项依目标插件是否齐全而定）");
        }
        else
        {
            Warn("已按 -NoProbe 跳过门禁 —— 只在明确知道风险时这么用");
        }

        Step("完成");
        Console.WriteLine($"  目标：{dst}");
        Console.WriteLine("  下一步：目标已在运行实例的 plugins/ 根下（v2 热插拔，1~3 秒自动加载，无需重启）；");
        Console.WriteLine("          验证可跑 --plugin-audit（重载/卸载审计）或看 采样日志.txt 的「已加载 N 个功能插件」。");
        return true;
    }

    // ---------------- 辅助 ----------------

    private static bool IsSharedOrContract(string fileName) =>
        fileName == ContractsDll || WinRtShared.Contains(fileName);

    /// <summary>从 exe 所在目录向上找仓库根（LolClientToolbox.sln）。dotnet run 时 BaseDirectory 在 bin 下。</summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LolClientToolbox.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（向上没找到 LolClientToolbox.sln）");
    }

    /// <summary>PluginId 可能是源码目录名，也可能是 plugin.json 里的 id（小写，如 side ↔ SidePlugin）。</summary>
    private static string? ResolveProjectDir(string repo, string pluginId)
    {
        var plugins = Path.Combine(repo, "src", "Plugins");
        if (!Directory.Exists(plugins)) return null;

        var direct = Path.Combine(plugins, pluginId);
        if (Directory.Exists(direct) && Directory.GetFiles(direct, "*.csproj").Length > 0) return direct;

        foreach (var dir in Directory.GetDirectories(plugins))
        {
            var mf = Path.Combine(dir, "plugin.json");
            if (!File.Exists(mf)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mf, Encoding.UTF8), JsonOpts);
                if (doc.RootElement.TryGetProperty("id", out var id) &&
                    string.Equals(id.GetString(), pluginId, StringComparison.OrdinalIgnoreCase))
                    return dir;
            }
            catch (JsonException) { /* 坏清单跳过，probe 阶段会报 */ }
        }
        return null;
    }

    private static readonly JsonDocumentOptions JsonOpts = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>取第一个非空 TargetFramework（PropertyGroup 可能是数组，条件编译各写一份）。</summary>
    private static string? ReadTargetFramework(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        return doc.Descendants()
            .Where(e => e.Name.LocalName == "TargetFramework")
            .Select(e => e.Value.Trim())
            .FirstOrDefault(v => v.Length > 0);
    }

    private static (int Code, string Output) RunProbe(string repo, string pluginsRoot)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--project");
        psi.ArgumentList.Add(Path.Combine("tools", "probe"));
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(pluginsRoot);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("dotnet 起不来");
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout + stderr);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            单插件装配（.NET 版）—— 复刻 tools/build-plugin.ps1

              dotnet run --project tools/build-plugin -- -PluginId <id> [-Target <plugins目录>] [-SourceDir <目录>] [-NoProbe]

              -PluginId   必填。源码目录名或 plugin.json 里的 id 都认（side / SidePlugin）
              -Target     目标 plugins 根目录，默认 build/dev/plugins；可给绝对路径
              -SourceDir  就绪产物目录；缺省取 .work/tasks/<id>/**/ready 里最新的，再退回 bin/Release/<TFM>
              -NoProbe    跳过 probe 门禁（只在明确知道风险时用）
            """);
    }

    private static void Step(string msg) => Console.WriteLine($"\n== {msg}");
    private static void Ok(string msg) => Console.WriteLine("  [OK] " + msg);
    private static void Info(string msg) => Console.WriteLine("  [..] " + msg);
    private static void Warn(string msg) => Console.WriteLine("  [!!] " + msg);

    private static bool Die(string msg)
    {
        Console.WriteLine("  [XX] " + msg);
        return false;
    }

    private sealed class Options
    {
        public string? PluginId;
        public string? Target = "build/dev/plugins";
        public string? SourceDir;
        public bool NoProbe;
        public bool Help;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i].TrimStart('-').ToLowerInvariant().Replace("-", "");
                switch (a)
                {
                    case "pluginid": o.PluginId = Next(args, ref i); break;
                    case "target": o.Target = Next(args, ref i); break;
                    case "sourcedir": o.SourceDir = Next(args, ref i); break;
                    case "noprobe": o.NoProbe = true; break;
                    case "h":
                    case "help": o.Help = true; break;
                    default:
                        // 允许位置参数直接给 id：dotnet run --project tools/build-plugin -- side
                        if (!args[i].StartsWith('-') && o.PluginId is null) o.PluginId = args[i];
                        break;
                }
            }
            return o;
        }

        private static string? Next(string[] args, ref int i) => i + 1 < args.Length ? args[++i] : null;
    }
}
