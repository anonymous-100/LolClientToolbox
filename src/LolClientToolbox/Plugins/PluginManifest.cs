using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>一个设置项的界面描述（宿主据此渲染通用设置行，插件不写任何 UI 代码）。</summary>
internal sealed class SettingSchema
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>bool | int | number | text | choice</summary>
    public string Type { get; set; } = "text";
    public JsonElement? Default { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public List<string>? Options { get; set; }
    public string Note { get; set; } = "";
    /// <summary>always = 设置窗默认可见；dev = 收进「开发者选项」。</summary>
    public string Show { get; set; } = "always";
}

/// <summary>
/// plugins/&lt;文件夹&gt;/plugin.json 的结构（API v2 向后兼容 v1）。
/// </summary>
/// <remarks>
/// 键名是小写（plugin.json 是给人手改的，camelCase 更自然），
/// 所以反序列化必须开 PropertyNameCaseInsensitive —— 默认大小写敏感，
/// 不开的话所有键都映射不上，插件会被静默跳过（2026-10-23 实测踩到）。
/// </remarks>
internal sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>插件自身版本号（可选，只用于展示与日志）。</summary>
    public string Version { get; set; } = "";
    /// <summary>插件使用的契约版本。缺省 = 1（v1 时代没有这个字段）。</summary>
    public int ApiVersion { get; set; } = 1;
    /// <summary>入口类型 "命名空间.类型名, 程序集名"；缺省则自动找第一个 ILolPlugin 实现。</summary>
    public string Entry { get; set; } = "";
    /// <summary>插件 dll 文件名；缺省用 &lt;Id&gt;.dll。</summary>
    public string Assembly { get; set; } = "";
    /// <summary>卡片排序，越小越靠上。</summary>
    public int Order { get; set; } = 100;
    /// <summary>缺省 true —— 清单里不写 enabled 就是启用，反过来太容易坑人。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// 文件变化时是否自动重载（缺省 true）。设为 false 时，覆盖 dll 不会立刻生效，
    /// 需要用户在「插件管理」里手动点重载 —— 给调试中的插件留一个稳定环境。
    /// </summary>
    public bool AutoReload { get; set; } = true;
    public string Description { get; set; } = "";
    public List<SettingSchema> Settings { get; set; } = new();

    /// <summary>显示名兜底：没写 name 就用 id。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public string AssemblyFile => string.IsNullOrWhiteSpace(Assembly) ? Id + ".dll" : Assembly;
}

/// <summary>plugin.json 的反序列化选项：大小写不敏感 + 允许 // 注释和尾随逗号。</summary>
internal static class ManifestJson
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static PluginManifest? Read(string path)
    {
        var m = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), Opts);
        if (m is null) return null;
        // 手写清单里可能把 settings 写成 null，补成空表
        m.Settings ??= new List<SettingSchema>();
        return m;
    }
}

/// <summary>插件槽位的生命周期状态（显式状态机，方便日志与界面展示）。</summary>
internal enum PluginState
{
    /// <summary>目录里发现了，还没加载。</summary>
    Discovered,
    /// <summary>正在校验/实例化/Init（此阶段注册的卡片不会显示）。</summary>
    Staging,
    /// <summary>正常运行。</summary>
    Active,
    /// <summary>清单禁用或用户在设置里关掉。</summary>
    Disabled,
    /// <summary>加载失败（清单错、dll 缺、依赖缺、Init 抛异常……）。</summary>
    Failed,
    /// <summary>正在卸载。</summary>
    Unloading,
    /// <summary>已卸载但程序集没被 GC 回收（还有线程/窗口/静态引用钉着）。</summary>
    Zombie,
}

internal static class PluginStateText
{
    public static string Of(PluginState s) => s switch
    {
        PluginState.Discovered => "待加载",
        PluginState.Staging => "校验中",
        PluginState.Active => "运行中",
        PluginState.Disabled => "已停用",
        PluginState.Failed => "加载失败",
        PluginState.Unloading => "卸载中",
        PluginState.Zombie => "僵尸（未回收）",
        _ => s.ToString(),
    };

    public static bool IsAlive(PluginState s) => s is PluginState.Active;
}
