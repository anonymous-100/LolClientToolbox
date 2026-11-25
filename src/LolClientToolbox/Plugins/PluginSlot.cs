using System;
using System.Collections.Generic;
using System.Reflection;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>
/// 一个插件的「槽位」：同一个 id 随着重载会产生多代，槽位只保留当前一代。
///
/// 为什么要有槽位而不是直接放两个 List：
///   · 插件的每一种外部注册（卡片、阶段/tick/WS 事件、PluginsChanged 订阅）
///     都必须能**按插件**精确摘除，否则卸载时总有委托残留把程序集钉住；
///   · 界面要展示每个插件的状态、版本、代际、失败原因；
///   · 卸载校验需要记住「这一代」的 ALC 弱引用。
/// </summary>
internal sealed class PluginSlot
{
    public PluginManifest Manifest { get; set; } = new();
    public string Folder { get; set; } = "";
    public int Generation { get; set; }

    public PluginLoadContext? Alc { get; set; }
    public Assembly? PluginAssembly { get; set; }
    public ILolPlugin? Instance { get; set; }
    public PluginSettingsStore? Store { get; set; }

    public PluginState State { get; set; } = PluginState.Discovered;
    public string LastError { get; set; } = "";
    /// <summary>加载时的文件指纹，用于判断目录里的 dll / 清单是否被换过。</summary>
    public string Fingerprint { get; set; } = "";
    public DateTime LoadedAt { get; set; } = DateTime.MinValue;
    /// <summary>Stop() 耗时（毫秒），用于发现「Stop 里干了重活」。</summary>
    public int StopMs { get; set; }
    /// <summary>Stop 之后的宿主收尾耗时（关窗 + 摘卡），分开统计便于定位卡在哪一段。</summary>
    public int WindowsMs { get; set; }
    public int CardsMs { get; set; }

    /// <summary>最近几次自动重载的时间。插件往自己目录写 dll 时会触发重载风暴，靠它刹车。</summary>
    public Queue<DateTime> ReloadTimes { get; } = new();
    /// <summary>自动重载被刹住（10 秒内已经重载太多次），等用户手动重载或文件再变。</summary>
    public bool AutoReloadSuspended { get; set; }

    // —— 归这个插件所有的注册项，卸载时逐项清 ——
    public List<CardAdapter> Cards { get; } = new();
    public List<Action<string>> PhaseHandlers { get; } = new();
    public List<Action<ClientSnapshot>> TickHandlers { get; } = new();
    public List<(string Uri, Action<PluginEvent> Handler)> EventHandlers { get; } = new();
    public List<Action> ChangedHandlers { get; } = new();

    public string Id => Manifest.Id;
    public string Name => Manifest.DisplayName;

    /// <summary>清掉所有指向插件程序集的强引用（卸载前必须做）。</summary>
    public void DropAssemblyReferences()
    {
        Instance = null;
        PluginAssembly = null;
        Alc = null;
        Store = null;
        Cards.Clear();
        PhaseHandlers.Clear();
        TickHandlers.Clear();
        EventHandlers.Clear();
        ChangedHandlers.Clear();
    }

    /// <summary>一行诊断文本，管理界面和日志共用。</summary>
    public string Describe()
    {
        var v = string.IsNullOrWhiteSpace(Manifest.Version) ? "" : $" v{Manifest.Version}";
        var g = Generation > 0 ? $" · 第 {Generation} 代" : "";
        return $"{Name}{v}（{Id}）{g} · {PluginStateText.Of(State)}";
    }
}
