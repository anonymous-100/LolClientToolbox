using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>
/// 把宿主自绘的 ActionCard 包成契约里的 ICard。
/// 全部方法内部都 marshalling 回 UI 线程（插件可以从后台线程直接调用）。
///
/// 热插拔相关：<see cref="Detach"/> 会把所有事件清空并销毁控件。
/// 卡片控件上挂着插件的 lambda —— 不清掉就会把插件程序集钉在内存里，卸载永远不完整。
/// </summary>
internal sealed class CardAdapter : ICard
{
    private readonly ActionCard _card;
    private bool _restoring;

    /// <summary>卡片排序号，来自 plugin.json 的 order。</summary>
    public int Order { get; }
    /// <summary>注册这张卡的插件 id / 名称：右键菜单靠它找说明文件和设置分区。</summary>
    public string PluginId { get; }
    public string PluginName { get; }

    public CardAdapter(ActionCard card, int order, string pluginId = "", string pluginName = "")
    {
        _card = card;
        Order = order;
        PluginId = pluginId;
        PluginName = pluginName;
    }

    public string Title => _card.CardTitle;
    public bool AutoOn => _card.AutoOn;
    public bool IsDisposed => _card.IsDisposed;

    /// <summary>背后的自绘控件，宿主排版（Dock/高度）时用。</summary>
    public ActionCard Control => _card;

    public event Action? Clicked;
    public event Action<bool>? AutoToggled;

    /// <summary>长按开始拖动（宿主在这里记下「拖的是哪张卡」）。</summary>
    public event EventHandler? DragStarted;
    /// <summary>拖动中，参数是鼠标的屏幕坐标。</summary>
    public event EventHandler<Point>? DragMoved;
    /// <summary>松手放下。</summary>
    public event EventHandler? DragDropped;

    /// <summary>由宿主在创建卡片后调用：把控件事件接到契约事件上。</summary>
    public void Wire()
    {
        _card.Click += (_, _) => Clicked?.Invoke();
        _card.AutoToggled += (_, _) => AutoToggled?.Invoke(_card.AutoOn);
        _card.DragStarted += (_, _) => DragStarted?.Invoke(this, EventArgs.Empty);
        _card.DragMoved += (_, pt) => DragMoved?.Invoke(this, pt);
        _card.DragDropped += (_, _) => DragDropped?.Invoke(this, EventArgs.Empty);
    }

    private void Ui(Action a)
    {
        try
        {
            if (_card.IsDisposed) return;
            if (_card.InvokeRequired) _card.BeginInvoke(a);
            else a();
        }
        catch { /* 窗口正在关闭 / 卡片已销毁 */ }
    }

    public void SetAuto(bool on, string note = "") => Ui(() => _card.SetAuto(on, note));
    public void SetRunning() => Ui(() => _card.SetState(CardState.Running));
    public void SetResult(bool ok, string text) =>
        Ui(() => _card.SetState(ok ? CardState.Done : CardState.Fail, text));

    /// <summary>结果展示 2.2 秒后自动还原（原来宿主里 RestoreLater 的逻辑，搬进适配器）。</summary>
    public void Restore()
    {
        if (_restoring) return;
        _restoring = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2200);
            Ui(() =>
            {
                _restoring = false;
                if (!_card.IsDisposed) _card.SetState(CardState.Idle);
            });
        });
    }

    /// <summary>
    /// 插件卸载时由宿主调用：断掉所有事件、从父容器摘掉、销毁控件。
    /// 必须在 UI 线程调用（宿主的重排/卸载都在 UI 线程）。
    /// </summary>
    public void Detach()
    {
        Clicked = null;
        AutoToggled = null;
        DragStarted = null;
        DragMoved = null;
        DragDropped = null;

        try
        {
            var menu = _card.ContextMenuStrip;
            _card.ContextMenuStrip = null;
            menu?.Dispose();

            if (_card.Parent is { } parent) parent.Controls.Remove(_card);
            if (!_card.IsDisposed) _card.Dispose();
        }
        catch { /* 卸载路径上不计较 */ }
    }
}
