using System;

namespace LolClientToolbox.Contracts;

/// <summary>
/// 插件 API 版本。宿主按这个版本号决定怎么对待一份插件清单。
///
/// 版本历史：
///   1 —— 初始版本：ILolPlugin + Init/Start/Stop，插件启动时一次性加载。
///   2 —— 热插拔：宿主可在运行中加载/卸载/重载插件；新增
///        <see cref="IPluginHost.PluginsDirectory"/>、<see cref="IPluginHost.RunOnUiThread"/>、
///        <see cref="IPluginHost.PluginsChanged"/>；对插件提出更严格的 Stop 收尾要求。
///
/// 兼容规则：宿主只保证「等于或低于自己 API 版本」的插件能加载；
/// 高于宿主版本的插件会被拒绝并在日志里写明需要升级工具箱。
/// 旧插件（apiVersion 缺省 = 1）不需要改代码即可继续运行。
/// </summary>
public static class PluginApi
{
    /// <summary>当前宿主实现的插件 API 版本。</summary>
    public const int Version = 2;
}

/// <summary>
/// 插件契约层 —— 宿主与插件之间「唯一」的共享类型定义。
///
/// 铁律：**任何跨边界传递的类型必须住在这里**（快照、事件、卡片、设置……）。
/// 插件不许引用宿主程序集；宿主也只许通过本程序集里的接口认识插件。
/// 这样任何一侧单独升级都不会把另一侧拖垮。
/// </summary>
public enum LogLevel
{
    /// <summary>阶段变化（界面里蓝色「阶段」徽章）。</summary>
    Phase,
    /// <summary>一般信息。</summary>
    Info,
    /// <summary>自动化动作（界面里金色「自动」徽章）。</summary>
    Auto,
    /// <summary>警告。</summary>
    Warn,
    /// <summary>错误。</summary>
    Error,
}

/// <summary>客户端一次状态快照。宿主持有采样循环，每个 tick 转发给所有插件。</summary>
public sealed class ClientSnapshot
{
    public bool ClientRunning { get; set; }
    /// <summary>gameflow-phase 原始值，如 "ReadyCheck"。</summary>
    public string Phase { get; set; } = "";
    /// <summary>本地化阶段名，如「等待接受」。</summary>
    public string PhaseText { get; set; } = "";
    /// <summary>结算/战绩可读结论。</summary>
    public string EogState { get; set; } = "";
    /// <summary>主窗口 "宽×高"。</summary>
    public string WindowRect { get; set; } = "";
    /// <summary>诊断串（端口/凭据来源/端点状态码）。</summary>
    public string Diag { get; set; } = "";
    public DateTime TakenAt { get; set; }
}

/// <summary>一条 LCU WebSocket 推送事件（uri / eventType / data 原文）。</summary>
public sealed class PluginEvent
{
    public string Uri { get; set; } = "";
    /// <summary>Create / Update / Delete。</summary>
    public string EventType { get; set; } = "";
    /// <summary>负载 JSON 原文。</summary>
    public string DataJson { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;
}

/// <summary>
/// 插件私有设置。持久化到 <c>plugins/&lt;插件id&gt;/settings.json</c>，
/// 与宿主全局 config.json 物理隔离 —— 插件卸载时它的设置跟着一起走，不留垃圾。
/// </summary>
public interface IPluginSettings
{
    /// <summary>本次启动时设置文件是否本来不存在（用于一次性迁移旧配置）。</summary>
    bool WasFresh { get; }
    T Get<T>(string key, T fallback);
    void Set<T>(string key, T value);
    void Save();
}

/// <summary>
/// 一张功能卡片。宿主用自绘 ActionCard 实现；插件只面向接口，不接触任何 WinForms 类型。
/// 所有方法都是线程安全的（插件可以从后台线程直接调用）。
/// </summary>
public interface ICard
{
    string Title { get; }
    bool AutoOn { get; }

    /// <summary>同步自动开关。note 是开关上的小字（如「守护中」「监听中」）。</summary>
    void SetAuto(bool on, string note = "");
    /// <summary>进入「执行中」态。</summary>
    void SetRunning();
    /// <summary>执行结果：ok=true 完成、false 失败；text 是徽章文字（如「已接受」）。</summary>
    void SetResult(bool ok, string text);
    /// <summary>请求宿主在展示一会儿后把卡片还原到空闲态（宿主内部控制时机）。</summary>
    void Restore();

    /// <summary>主体被点＝立刻执行一次。在 UI 线程触发 —— 别在这里做耗时操作，丢到 Task.Run。</summary>
    event Action? Clicked;
    /// <summary>自动开关被切换。在 UI 线程触发。</summary>
    event Action<bool>? AutoToggled;
}

/// <summary>
/// 宿主提供给插件的全部服务。
///
/// 线程模型（重要，写插件前必读）：
///   · <see cref="OnPhaseChanged"/> / <see cref="Subscribe"/> 的回调在 WebSocket 接收线程；
///   · <see cref="OnTick"/> 在宿主持有的轮询线程；
///   · <see cref="ICard.Clicked"/> / <see cref="ICard.AutoToggled"/> 在 UI 线程。
///   · <see cref="Log"/> / <see cref="SetStatus"/> / <see cref="ICard"/> 的全部方法都是线程安全的。
///   · <see cref="GetAsync"/> / <see cref="PostAsync"/> 内部是共享 HttpClient，可并发调用。
/// </summary>
public interface IPluginHost
{
    /// <summary>exe 所在目录。</summary>
    string AppDirectory { get; }
    /// <summary>是否处于 --selftest 自测模式（截图用，不要弹窗）。</summary>
    bool IsSelfTest { get; }
    /// <summary>最近一次快照；可能为 null（还没采到过）。</summary>
    ClientSnapshot? LastSnapshot { get; }
    string CurrentPhase { get; }
    bool ClientRunning { get; }

    /// <summary>写一行日志（界面列表 + 磁盘文件各一份）。线程安全。</summary>
    void Log(LogLevel level, string message, string note = "");
    /// <summary>更新底部状态行。线程安全。</summary>
    void SetStatus(string text, bool warn = false);

    /// <summary>
    /// 注册一张卡片。排列顺序由插件清单 plugin.json 的 "order" 决定（越小越靠上），
    /// 部署方改 json 就能调顺序，不用重新编译。
    /// 必须在 <see cref="ILolPlugin.Init"/> 里调用；同一插件重复注册会被拒绝并返回 null。
    /// </summary>
    ICard? RegisterCard(string title, string desc, bool showAuto);

    /// <summary>订阅阶段变化。handler 在后台线程被调用。</summary>
    void OnPhaseChanged(Action<string> handler);
    /// <summary>订阅周期 tick（宿主采样节奏，订阅连通后约 8 秒一次）。handler 在后台线程。</summary>
    void OnTick(Action<ClientSnapshot> handler);
    /// <summary>订阅 LCU WebSocket 事件，uri 形如 /lol-matchmaking/v1/ready-check。handler 在 WS 线程。</summary>
    void Subscribe(string uri, Action<PluginEvent> handler);

    /// <summary>LCU GET。凭据由宿主自动带上；返回 (状态码, 正文)。未连上客户端时状态码为 -1。</summary>
    Task<(int Status, string Body)> GetAsync(string path);
    /// <summary>LCU POST。</summary>
    Task<bool> PostAsync(string path, string body = "{}");
    /// <summary>
    /// LCU POST（带状态码）。需要区分「成功 / 404 没数据 / 其他错误」时用这个 ——
    /// 比如接受对局确认框时，404 是「现在没有确认框」，属于正常情况不是故障。
    /// </summary>
    Task<(bool Ok, int Status, string Body)> PostExAsync(string path, string body = "{}");
    /// <summary>确保已连上客户端（会尝试重新读取凭据）。没连上返回 false。</summary>
    bool EnsureClient();

    /// <summary>
    /// 【仅限迁移用】读旧版全局 config.json 里的键（按文件内容读，不经过宿主设置类）。
    /// 新插件不要用这个 —— 自己的设置放在 <see cref="ILolPlugin.Init"/> 拿到的
    /// <see cref="IPluginSettings"/> 里。
    /// </summary>
    T GetLegacy<T>(string key, T fallback);

    /// <summary>
    /// 把插件自建的窗口摆到主窗口右侧，并让它跟着主窗口一起移动。
    ///
    /// 用途：插件的独立窗口不要用 ShowDialog（模态）—— 那会挡住主窗口的其他功能。
    /// 正确姿势：插件自己 new Form、自己调 Show()（非模态），再把窗口句柄交给宿主定位。
    /// 宿主只负责摆位置和跟随移动，不接管窗口的任何行为。
    /// </summary>
    /// <param name="hwnd">插件窗口的句柄（Form.Handle）。</param>
    /// <param name="width">窗口宽度（像素）。</param>
    /// <param name="height">窗口高度（像素）。</param>
    void ShowAuxWindow(IntPtr hwnd, int width, int height);

    /// <summary>
    /// 找**别的插件**提供的能力（按接口找，找不到返回 null）。
    ///
    /// 例：<c>host.GetService&lt;IVideoSwitcher&gt;()</c> 拿到「看视频」插件，
    /// 然后死亡检测插件就能指挥它切出去/切回来，自己完全不用碰窗口和焦点。
    ///
    /// 注意：只能在 <see cref="ILolPlugin.Start"/> 及之后调用 —— Init 阶段后面的插件还没加载。
    /// 拿不到是正常情况（对方没装 / 在清单里被禁用），不要当成错误。
    /// </summary>
    T? GetService<T>() where T : class;

    // ================= API v2 新增（一律追加在末尾，保持旧插件二进制兼容） =================

    /// <summary>
    /// 插件根目录（通常是 <c>AppDirectory/plugins</c>）。
    /// 热插拔场景下插件可以在这里放自己的数据文件，但**不要**直接改别的插件目录。
    /// </summary>
    string PluginsDirectory { get; }

    /// <summary>
    /// 把一段代码丢回 UI 线程执行（内部用 BeginInvoke，不阻塞调用方）。
    /// 插件要 new Form / 操作自己的控件时必须走这里 —— 后台线程直接碰控件会崩。
    /// </summary>
    void RunOnUiThread(Action action);

    /// <summary>
    /// 有插件被加载 / 卸载 / 重载后触发（在后台线程）。
    ///
    /// 典型用法：插件在 Start 里没找到某个服务（<see cref="GetService{T}"/> 返回 null），
    /// 订阅这个事件，等对方插件被热加载进来后再取一次。
    /// 处理器会随本插件卸载自动摘除，不会因此泄漏。
    /// </summary>
    event Action? PluginsChanged;
}

/// <summary>插件入口。每个插件 DLL 里必须有一个 public 无参构造的类型实现它。</summary>
public interface ILolPlugin
{
    string Id { get; }
    string Name { get; }
    /// <summary>
    /// 初始化：注册卡片、读设置、订阅事件。宿主加载插件时调用一次。
    /// <paramref name="settings"/> 是本插件的私有设置存储（plugins/&lt;id&gt;/settings.json），
    /// 与宿主及其他插件物理隔离。
    /// </summary>
    void Init(IPluginHost host, IPluginSettings settings);
    /// <summary>全部插件加载完后调用。可以开始跑后台任务。</summary>
    void Start();
    /// <summary>
    /// 停止插件：取消任务、关闭自己的窗口、释放句柄、保存设置。
    ///
    /// **热插拔要求（API v2 起强制）**：
    ///   · 必须幂等 —— 可能因为卸载、重载、程序退出被调用多次；
    ///   · 必须 ≤500ms 返回 —— 宿主在 UI 线程调用它，卡住就是整个界面卡住；
    ///   · 后台线程必须在这里停下（IsBackground + 取消标志 + Join ≤2s；正常应在几十毫秒内退出，
    ///     Join 只是上限兜底）；
    ///   · 插件自己 new 的 Form 必须在这里 Close + Dispose，否则程序集无法卸载；
    ///   · 不要在这里再调 LCU 长请求；需要收尾的动作做成本地/短超时。
    /// 违反以上约定的插件仍能运行，但热更新时会被标记为「僵尸」并留在内存里。
    /// </summary>
    void Stop();
}

/// <summary>
/// 可选接口：自测模式（--selftest）时宿主会调用，用于把自动化开关摆到「开」的状态再截图。
/// 正常运行时不会被调用。
/// </summary>
public interface ISelfTestAware
{
    void OnSelfTest();
}

/// <summary>
/// 可选接口：宿主设置窗点「保存」后调用。插件在这里把卡片开关、
/// 缓存的上次设置等同步到最新值（比如用户在设置窗里改了「自动接收」勾选）。
/// </summary>
public interface ISettingsChangedAware
{
    void OnSettingsChanged();
}

/// <summary>
/// 可选接口：**插件之间互相提供能力**的唯一通道。
///
/// 背景：插件各自在自己的 <c>AssemblyLoadContext</c> 里，彼此看不见类型，
/// 唯一共享的是本契约程序集。所以「一个插件想指挥另一个插件」必须把能力
/// 声明成这里的接口 —— 提供方的插件类型实现它，使用方通过
/// <see cref="IPluginHost.GetService{T}"/> 拿到实例。
///
/// 约定：
///   · 使用方**必须接受拿不到**（返回 null）—— 对方插件可能被禁用或没装；
///   · 提供方的方法不许抛异常到使用方（内部 try/catch + 自己记日志）；
///   · 在 <see cref="ILolPlugin.Start"/> 里取服务，别在 Init 里取（那时后面的插件还没加载）。
/// </summary>
public interface IVideoSwitcher
{
    /// <summary>当前是否处于「切出去看视频」状态（由提供方自己维护）。</summary>
    bool InVideoMode { get; }

    /// <summary>切出去看视频。已是视频模式、或前台本来就是浏览器时应当什么都不做。</summary>
    /// <param name="reason">触发原因，只进日志（如「死亡 12s」）。</param>
    void SwitchOut(string reason);

    /// <summary>关闭视频回到游戏。不在视频模式时应当什么都不做。</summary>
    /// <param name="reason">触发原因，只进日志（如「已复活」）。</param>
    void SwitchBack(string reason);
}
