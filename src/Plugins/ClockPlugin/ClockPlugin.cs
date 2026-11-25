using System;
using System.Threading.Tasks;
using LolClientToolbox.Contracts;

namespace ClockPlugin;

/// <summary>
/// 会话时钟（demo）—— 验证「scratchpad → build-plugin → 热插拔接入」全流程的最小插件。
/// 零客户端依赖、零 WinRT 依赖：不连 LCU，不做 OCR，任何环境都能加载。
/// 行为：卡片显示会话时长；点击卡片 → 徽章显示当前时刻与已运行时长，并写一条日志。
/// </summary>
public sealed class ClockPlugin : ILolPlugin
{
    private IPluginHost _host = null!;
    private ICard _card = null!;
    private DateTime _initAt;
    private int _clicks;

    public string Id => "clock";
    public string Name => "会话时钟";

    public void Init(IPluginHost host, IPluginSettings settings)
    {
        _host = host;
        _initAt = DateTime.Now;
        _card = host.RegisterCard(Name, "点击查看会话时长", showAuto: false)!;
        _card.Clicked += () => Task.Run(Report);
        _host.Log(LogLevel.Auto, "会话时钟插件已加载（demo：验证热插拔流水线）");
    }

    public void Start() { }

    public void Stop()
    {
        // Stop 规范：只清自己的东西（本插件无线程无窗口，仅留日志）；卡片由宿主回收。
        _host.Log(LogLevel.Auto, $"会话时钟已停止 · 本次会话共记录 {_clicks} 次查询");
    }

    private void Report()
    {
        _clicks++;
        var span = DateTime.Now - _initAt;
        var text = $"{DateTime.Now:HH:mm:ss} · 已运行 {(int)span.TotalMinutes}分{span.Seconds:00}秒";
        _card.SetRunning();
        _host.Log(LogLevel.Auto, $"会话时钟 · {_clicks} 次点击 · {text}");
        _host.SetStatus($"✓ 会话时钟：{text}");
        _card.SetResult(true, text);
        _card.Restore();
    }
}
