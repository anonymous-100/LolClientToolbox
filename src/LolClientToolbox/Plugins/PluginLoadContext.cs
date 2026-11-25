using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace LolClientToolbox.Plugins;

/// <summary>
/// 单个插件（单代际）的程序集加载上下文。
///
/// 设计要点（热插拔的根基）：
///   ① isCollectible: true —— 卸载后 GC 可以真正回收这段程序集，宿主不重启也能换代码；
///   ② 依赖解析优先复用默认上下文（Contracts / BCL / 共享 WinRT 运行时），
///      保证跨边界类型同一性，也避免 WinRT 全局单例被初始化两份；
///   ③ 其余依赖按 <c>&lt;插件&gt;.deps.json</c> 解析（AssemblyDependencyResolver），
///      没 deps.json 就退回「插件目录里按名字找 dll」；
///   ④ 一律 <see cref="AssemblyLoadContext.LoadFromStream"/> 读进内存加载 ——
///      LoadFromAssemblyPath 在 Windows 上会锁住文件，运行中就没法覆盖 dll 了。
///
/// ⚠ 2026-11-25 实测（tools/alc-probe）：
///   **绝对不要在 ALC 的字段里缓存 Assembly**（比如 <c>Dictionary&lt;string, Assembly&gt;</c>）。
///   哪怕只是自引用，也会让 ALC 永远回收不掉（同一份 dll，去掉缓存后立刻可回收）。
///   依赖解析交给运行时的绑定缓存即可：同一个依赖名在一个 ALC 里只会走到 Load 一次。
///
/// 注意：可回收 ALC 不支持 C++/CLI 混合程序集，ReadyToRun 也会被忽略（退化成 JIT）。
/// 对本项目的纯 C# 插件没有影响。
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly string _dir;
    private readonly AssemblyDependencyResolver? _resolver;

    public PluginLoadContext(string pluginId, int generation, string mainDllPath)
        : base($"plugin:{pluginId}:g{generation}", isCollectible: true)
    {
        _dir = Path.GetDirectoryName(Path.GetFullPath(mainDllPath))!;

        // deps.json 是「插件自带的依赖清单」。有它就用官方解析器，
        // 没有就退回目录探测 —— 两种都支持，老插件不用改。
        try
        {
            var deps = Path.ChangeExtension(mainDllPath, ".deps.json");
            if (File.Exists(deps)) _resolver = new AssemblyDependencyResolver(mainDllPath);
        }
        catch
        {
            _resolver = null;   // deps.json 坏了不致命，退回目录探测
        }
    }

    /// <summary>从字节流加载（不锁文件，运行中可覆盖 dll）。</summary>
    public Assembly LoadFromFile(string path)
    {
        using var fs = new MemoryStream(File.ReadAllBytes(path), writable: false);
        return LoadFromStream(fs);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        // ① 默认上下文已有同名程序集 → 复用。
        //    这是 Contracts 类型同一性的保证，也是 WinRT 全局单例只初始化一份的关键。
        foreach (var a in Default.Assemblies)
        {
            if (string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                return a;
        }

        // ② deps.json 解析
        var path = _resolver?.ResolveAssemblyToPath(name);
        if (path is not null && File.Exists(path)) return LoadFromFile(path);

        // ③ 插件目录探测（兼容没有 deps.json 的手工插件）
        var local = Path.Combine(_dir, name.Name + ".dll");
        if (File.Exists(local)) return LoadFromFile(local);

        // ④ 返回 null → 交给默认上下文继续找（框架程序集）
        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        try
        {
            var path = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path is null)
            {
                foreach (var candidate in new[]
                         {
                             Path.Combine(_dir, unmanagedDllName),
                             Path.Combine(_dir, unmanagedDllName + ".dll"),
                             Path.Combine(_dir, "runtimes", "win-x64", "native", unmanagedDllName + ".dll"),
                         })
                {
                    if (File.Exists(candidate)) { path = candidate; break; }
                }
            }
            return path is not null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;   // 交给默认探测
        }
    }
}
