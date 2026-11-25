using System;
using System.Threading.Tasks;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>
/// Init 时递给插件的宿主上下文。
///
/// 为什么不让插件直接拿 MainForm：
///   ① 插件只应该看见契约，看不见宿主内部类型（版本演进时不会互相绑死）；
///   ② 所有「注册类」操作（卡片/事件/订阅）必须知道**是哪个插件**注册的，
///      卸载时才能精确摘除 —— 这正是热插拔不泄漏的关键。
/// </summary>
internal sealed class PluginInitContext : IPluginHost
{
    private readonly PluginManager _mgr;
    private readonly PluginSlot _slot;
    private readonly IPluginHost _inner;

    public PluginInitContext(PluginManager mgr, PluginSlot slot, IPluginHost inner)
    {
        _mgr = mgr;
        _slot = slot;
        _inner = inner;
    }

    public string AppDirectory => _inner.AppDirectory;
    public string PluginsDirectory => _inner.PluginsDirectory;
    public bool IsSelfTest => _inner.IsSelfTest;
    public ClientSnapshot? LastSnapshot => _inner.LastSnapshot;
    public string CurrentPhase => _inner.CurrentPhase;
    public bool ClientRunning => _inner.ClientRunning;

    public void Log(LogLevel level, string message, string note = "") => _inner.Log(level, message, note);
    public void SetStatus(string text, bool warn = false) => _inner.SetStatus(text, warn);
    public void RunOnUiThread(Action action) => _inner.RunOnUiThread(action);

    public ICard? RegisterCard(string title, string desc, bool showAuto) =>
        _mgr.RegisterCard(_slot, title, desc, showAuto);

    public void OnPhaseChanged(Action<string> handler) => _mgr.AddPhaseHandler(_slot, handler);
    public void OnTick(Action<ClientSnapshot> handler) => _mgr.AddTickHandler(_slot, handler);
    public void Subscribe(string uri, Action<PluginEvent> handler) => _mgr.AddEventHandler(_slot, uri, handler);

    public Task<(int Status, string Body)> GetAsync(string path) => _inner.GetAsync(path);
    public Task<bool> PostAsync(string path, string body = "{}") => _inner.PostAsync(path, body);
    public Task<(bool Ok, int Status, string Body)> PostExAsync(string path, string body = "{}") =>
        _inner.PostExAsync(path, body);
    public bool EnsureClient() => _inner.EnsureClient();
    public void ShowAuxWindow(IntPtr hwnd, int width, int height) =>
        _inner.ShowAuxWindow(hwnd, width, height);
    public T GetLegacy<T>(string key, T fallback) => _inner.GetLegacy<T>(key, fallback);

    /// <summary>
    /// 插件间服务发现：返回代理（见 PluginManager.FindService 的注释）。
    /// 提供方热重载后，这里拿到的东西自动指向新版本。
    /// </summary>
    public T? GetService<T>() where T : class => _mgr.FindService<T>();

    /// <summary>
    /// 订阅「插件集合变化」。处理器登记在槽位上，插件卸载时自动摘除，
    /// 不会因为订阅了宿主事件而导致程序集回收不掉。
    /// </summary>
    public event Action? PluginsChanged
    {
        add { if (value is not null) _mgr.AddPluginsChangedHandler(_slot, value); }
        remove { if (value is not null) _mgr.RemovePluginsChangedHandler(_slot, value); }
    }
}
