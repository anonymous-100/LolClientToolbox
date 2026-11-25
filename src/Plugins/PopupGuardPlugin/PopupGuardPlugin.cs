using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LolClientToolbox.Contracts;

namespace PopupGuardPlugin;

/// <summary>
/// 弹窗守护 —— 对局中，把新弹到游戏窗口上面、盖住画面的窗口立刻最小化。
///
/// 判定链（每一条都是必要的，少一条就会误伤）：
///   ① 门控：只认「对局窗口存在」。不用 gameflow-phase —— 加载中 / 重连中 phase
///      来回跳，但游戏窗口一直在；反过来 phase 说在局内、窗口还没起来时也不该乱动。
///   ② Z 序：EnumWindows 从顶到底枚举，「排在游戏窗口前面」＝盖在它上面，
///      与窗口有没有被选中 / 是不是前台完全无关（需求里特别强调了这点）。
///   ③ 矩形相交：盖上来但不在游戏那块区域（比如在另一块屏）不算。
///   ④ 主副屏：游戏窗口不在主屏 → 整局停用；覆盖窗口中心在副屏 → 不动它。
///   ⑤ 基线：一局开始时已经盖在游戏上面的窗口记下来，全程不动。
///      只处理「局中新增」的覆盖者 —— 否则每次开局都会把常驻浮窗/工具条全最小化。
///   ⑥ 白名单：内置排除（工具箱自身、游戏/客户端、系统外壳） + 用户长期白名单
///      + **本局临时白名单**（手动切出并停留够久自动加入，换局清空）。
///   ⑦ 手动切出：前台离开游戏到某个普通应用窗口时，**整个守护暂停**；
///      切回游戏自动恢复。停留超过 dwellMs 的那个窗口会被记进本局临时白名单。
///
/// 「立即」怎么做到：装 WinEvent 钩子（CREATE/SHOW/HIDE/REORDER/FOREGROUND/CLOAK），
/// 窗口一出现消息循环就被唤醒立刻扫描；同时保留 150ms 轮询兜底，钩子装不上也不瞎。
///
/// 注意：ShowWindow(SW_MINIMIZE) 对提权进程（UIPI 高完整性）可能失败，
/// 所以每次都复查 IsIconic，失败记 Warn 但绝不重试到刷屏。
/// </summary>
public sealed class PopupGuardPlugin : ILolPlugin, ISettingsChangedAware, ISelfTestAware
{
    private IPluginHost _host = null!;
    private IPluginSettings _settings = null!;
    private ICard _card = null!;

    // ---- 配置（UI 线程写、扫描线程读，统一走 _cfgLock 快照）----
    private readonly object _cfgLock = new();
    private bool _auto;
    private string _whitelistRaw = "";
    private bool _pauseWhenSwitchedOut;
    private int _dwellMs;
    private int _holdMs;
    private int _pollMs;
    private int _cooldownMs;
    private volatile int _pollSnapshot = 150;

    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _resetRequested;
    private Win32.WinEventProc? _hookProc;      // 必须留着引用，否则委托被 GC 后钩子会失效
    private readonly List<IntPtr> _hooks = new();

    // ---- 扫描状态（只在 _thread 上访问）----
    private IntPtr _gameHwnd;
    private bool _baselineReady;
    private readonly HashSet<IntPtr> _known = new();
    private readonly Dictionary<IntPtr, DateTime> _firstSeen = new();
    private readonly Dictionary<IntPtr, DateTime> _handled = new();   // MaxValue = 已成功，不再管
    private bool _hasGameRect;
    private Win32.RECT _lastGameRect;
    private int _stableTicks;
    private string _lastNote = "";
    private DateTime _lastNoteAt = DateTime.MinValue;
    private DateTime _lastErrAt = DateTime.MinValue;

    // ---- 手动切出 / 本局临时白名单 ----
    private readonly List<SessionEntry> _sessionWhitelist = new();
    private volatile int _sessionCount;
    private IntPtr _awayHwnd;
    private DateTime _awaySince;                 // MaxValue = 该窗口已加过白名单，不再重复

    public string Id => "popupguard";
    public string Name => "弹窗守护";

    // ================= 生命周期 =================

    public void Init(IPluginHost host, IPluginSettings settings)
    {
        _host = host;
        _settings = settings;
        ReloadSettings();

        _card = host.RegisterCard(Name,
            "盖住画面就最小化 ｜ 手动切出自动暂停，停留够久加入本局白名单 ｜ 副屏不动", showAuto: true)!;
        // 自动类功能没有「手动按一次」的语义，整张卡 = 开关（两个点击区接同一入口）。
        // 只接 Clicked 不接 AutoToggled 会导致轨道开关点了没反应（老 bug，别再犯）。
        _card.Clicked += () => SetAuto(!_auto, "卡片");
        _card.AutoToggled += on => SetAuto(on, "开关");
        SyncCard();
    }

    public void Start()
    {
        if (_host.IsSelfTest) return;   // 自测只截图，别起后台线程
        _stop = false;
        _resetRequested = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "popupguard" };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        // 线程可能正卡在 MsgWaitForMultipleObjects 里等一个 pollMs（默认 150ms，
        // 但用户可以在设置里调大），给足时间让它退出并把 WinEvent 钩子摘干净。
        try { _thread?.Join(2000); } catch { /* 退出时不计较 */ }
        _thread = null;
    }

    public void OnSettingsChanged()
    {
        ReloadSettings();
        SyncCard();
        _resetRequested = true;        // 配置变了，让扫描线程重建基线、重看本局临时白名单
    }

    public void OnSelfTest()
    {
        _auto = true;
        SyncCard();
    }

    // ================= 设置 / 卡片 =================

    private sealed class Cfg
    {
        public bool Auto;
        public string[] Whitelist = Array.Empty<string>();
        public bool PauseWhenSwitchedOut;
        public int DwellMs, HoldMs, PollMs, CooldownMs;
    }

    private Cfg Snapshot()
    {
        lock (_cfgLock)
        {
            return new Cfg
            {
                Auto = _auto,
                Whitelist = SplitRules(_whitelistRaw),
                PauseWhenSwitchedOut = _pauseWhenSwitchedOut,
                DwellMs = _dwellMs,
                HoldMs = _holdMs,
                PollMs = _pollMs,
                CooldownMs = _cooldownMs,
            };
        }
    }

    private static string[] SplitRules(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw
            .Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();
    }

    private void ReloadSettings()
    {
        lock (_cfgLock)
        {
            _auto = _settings.Get("auto", true);
            _whitelistRaw = _settings.Get("whitelist", "");
            _pauseWhenSwitchedOut = _settings.Get("pauseWhenSwitchedOut", true);
            _dwellMs = Math.Clamp(_settings.Get("dwellMs", 5000), 500, 120000);
            _holdMs = Math.Clamp(_settings.Get("holdMs", 0), 0, 10000);
            _pollMs = Math.Clamp(_settings.Get("pollMs", 150), 50, 2000);
            _cooldownMs = Math.Clamp(_settings.Get("cooldownMs", 3000), 200, 60000);
            _pollSnapshot = _pollMs;
        }
    }

    private void SyncCard()
    {
        string note = !_auto ? "" :
            (_sessionCount > 0 ? $"守护中 · 本局豁免{_sessionCount}" : "守护中");
        _card.SetAuto(_auto, note);
    }

    /// <summary>开关的唯一入口：卡片主体、右侧轨道、设置窗最后都走这里。</summary>
    private void SetAuto(bool on, string trigger)
    {
        if (_auto == on) { SyncCard(); return; }

        _auto = on;
        _settings.Set("auto", on);
        _settings.Save();
        SyncCard();
        _resetRequested = true;

        _host.Log(LogLevel.Info, on ? "弹窗守护已开启" : "弹窗守护已关闭",
            $"（{trigger}）" + (on ? "对局中新弹出的遮挡窗口会被最小化" : "不再动任何窗口"));
        _host.SetStatus(on
            ? "● 弹窗守护已开启：盖住画面就最小化，手动切出自动暂停（只管主屏）"
            : "弹窗守护已关闭");
    }

    // ================= 消息循环 + 事件钩子 =================

    private void Loop()
    {
        try { InstallHooks(); }
        catch (Exception ex) { _host.Log(LogLevel.Warn, "弹窗守护：事件钩子初始化失败", ex.Message); }

        try
        {
            while (!_stop)
            {
                int wait = _pollSnapshot;
                uint r = Win32.MsgWaitForMultipleObjects(0, IntPtr.Zero, false, (uint)wait, Win32.QS_ALLINPUT);
                if (r == Win32.WAIT_OBJECT_0)
                {
                    // WinEvent 的 OUTOFCONTEXT 回调要靠消息泵才会被调用。
                    // 抽干队列（限次，避免窗口风暴时卡死在这一步），然后立刻扫描。
                    int guard = 0;
                    while (guard++ < 128 && Win32.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Win32.PM_REMOVE))
                    {
                        Win32.TranslateMessage(ref msg);
                        Win32.DispatchMessage(ref msg);
                    }
                }
                else if (r == Win32.WAIT_FAILED)
                {
                    Thread.Sleep(Math.Max(20, wait));   // 等不了消息也不能空转
                }

                try { ScanOnce(); }
                catch (Exception ex) { ThrottledError(ex); }
            }
        }
        finally
        {
            foreach (var h in _hooks)
            {
                try { Win32.UnhookWinEvent(h); } catch { /* 退出时不计较 */ }
            }
            _hooks.Clear();
        }
    }

    private void InstallHooks()
    {
        _hookProc = OnWinEvent;
        const uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;
        AddHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND, flags);
        // 0x8000..0x8004 = CREATE / DESTROY / SHOW / HIDE / REORDER，
        // 刻意避开 0x800B LOCATIONCHANGE：那个事件太密，会把线程吵死。
        AddHook(Win32.EVENT_OBJECT_CREATE, Win32.EVENT_OBJECT_REORDER, flags);
        AddHook(Win32.EVENT_OBJECT_CLOAKED, Win32.EVENT_OBJECT_UNCLOAKED, flags);

        if (_hooks.Count == 0)
            _host.Log(LogLevel.Warn, "弹窗守护：窗口事件钩子没装上",
                "已降级为纯轮询，响应延迟取决于 pollMs（默认 150ms）");
    }

    private void AddHook(uint min, uint max, uint flags)
    {
        IntPtr h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _hookProc!, 0, 0, flags);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    /// <summary>
    /// 回调里什么都不做：消息到达本身就会让 MsgWaitForMultipleObjects 立刻返回，
    /// 紧接着的 ScanOnce 才是真正干活的地方。回调中绝不碰窗口、绝不打日志。
    /// </summary>
    private static void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint threadId, uint eventTime) { }

    // ================= 每轮扫描 =================

    private void ScanOnce()
    {
        var cfg = Snapshot();

        if (!cfg.Auto) { ClearAll(); return; }
        if (_resetRequested) { _resetRequested = false; ClearAll(); }

        // ① 门控：对局窗口在不在。已有句柄先复用，省掉每轮全量枚举。
        IntPtr game = _gameHwnd;
        if (!Win32.IsGameWindow(game))
        {
            game = Win32.FindGameWindow();
            if (game == IntPtr.Zero) { ClearAll(); _lastNote = ""; return; }
            _gameHwnd = game;
            ClearOverlayState();
            _hasGameRect = false;
            _stableTicks = 0;
            _host.Log(LogLevel.Info, "弹窗守护：发现对局窗口",
                $"当前阶段 {_host.CurrentPhase} ｜ 等画面尺寸稳定后建立基线");
        }

        var gi = Win32.Inspect(game);
        if (gi is null || gi.Rect.Width <= 0 || gi.Rect.Height <= 0) { ClearOverlayState(); return; }

        // 开局切全屏有动画，窗口矩形还在变：等连续 3 轮（≈450ms）不变再建立基线，
        // 否则「游戏还没铺满 → 一堆窗口不算相交 → 铺满后全变成新覆盖者」会集体误伤。
        if (!_hasGameRect || !SameRect(_lastGameRect, gi.Rect))
        {
            _lastGameRect = gi.Rect;
            _hasGameRect = true;
            _stableTicks = 1;
            ClearOverlayState();
            return;
        }
        if (_stableTicks < 3)
        {
            _stableTicks++;
            ClearOverlayState();
            return;
        }

        // ② 主副屏之一：游戏不在主屏，整局停用（用户明确要求不对副屏生效）。
        var displays = Win32.Displays();
        if (!Win32.IsOnPrimary(gi.Rect, displays))
        {
            NoteOnce("弹窗守护：对局窗口不在主屏，本局不生效");
            ClearOverlayState();
            return;
        }
        _lastNote = "";

        var now = DateTime.UtcNow;

        // ③ 手动切出：前台离开游戏、落到某个普通应用窗口。
        //    停留计时与「是否暂停」是两件事 —— 关掉暂停时，dwell 白名单照样要生效。
        bool inGame = UserInGame(game, gi.Pid, out IntPtr away);
        bool justSwitched = inGame ? false : TrackAway(away, now, cfg.DwellMs);
        if (inGame)
        {
            bool wasAway = _awayHwnd != IntPtr.Zero;
            ResetAway();
            if (wasAway && cfg.PauseWhenSwitchedOut)
                _host.Log(LogLevel.Info, "弹窗守护已恢复", "已切回游戏窗口");
        }
        if (!inGame && cfg.PauseWhenSwitchedOut)
        {
            if (justSwitched)
                _host.Log(LogLevel.Info, "弹窗守护已暂停", "检测到你手动切出了游戏；切回游戏自动恢复");
            return;                       // 整个守护不生效，一个窗口都不动
        }

        // ④ Z 序：只在游戏窗口之前的窗口才算「盖在它上面」。
        var z = Win32.ZOrderWindows();
        int idx = z.IndexOf(game);
        if (idx < 0) { ClearOverlayState(); return; }

        int ownPid = Environment.ProcessId;
        var current = new HashSet<IntPtr>();
        var candidates = new List<Win32.WindowInfo>();

        for (int i = 0; i < idx; i++)
        {
            IntPtr h = z[i];
            if (h == game) continue;

            var w = Win32.Inspect(h);
            if (w is null || w.Iconic) continue;
            if (!IsCandidate(w, cfg, ownPid)) continue;
            if (!Win32.Overlaps(w.Rect, gi.Rect)) continue;
            // ⑤ 主副屏之二：窗口中心在副屏（或屏幕外）一律不动。
            if (!Win32.IsOnPrimary(w.Rect, displays)) continue;

            current.Add(h);
            candidates.Add(w);
        }

        // ⑥ 基线：开局时已经盖着的窗口，本局全程豁免。
        if (!_baselineReady)
        {
            _baselineReady = true;
            _known.Clear();
            foreach (var h in current) _known.Add(h);
            _host.Log(LogLevel.Info, "弹窗守护已就绪",
                $"基线 {current.Count} 个覆盖窗口（开局前就在的，不动）；之后新弹出来的才处理");
            return;
        }

        // 不再盖着的窗口：从跟踪表里清掉，下次再弹上来仍算「新」。
        _known.RemoveWhere(h => !current.Contains(h));
        foreach (var k in _firstSeen.Keys.Where(k => !current.Contains(k)).ToArray()) _firstSeen.Remove(k);
        foreach (var k in _handled.Keys.Where(k => !current.Contains(k)).ToArray()) _handled.Remove(k);

        foreach (var w in candidates)
        {
            if (_handled.TryGetValue(w.Hwnd, out var at))
            {
                if (at == DateTime.MaxValue) continue;                                   // 上次成功
                if (now - at < TimeSpan.FromMilliseconds(cfg.CooldownMs)) continue;      // 上次失败，冷却中
                _handled.Remove(w.Hwnd);                                                 // 冷却到了，再试一次
            }

            if (!_known.Contains(w.Hwnd) && !_firstSeen.ContainsKey(w.Hwnd))
                _firstSeen[w.Hwnd] = now;

            if (!_firstSeen.TryGetValue(w.Hwnd, out var first)) continue;
            if (now - first < TimeSpan.FromMilliseconds(cfg.HoldMs)) continue;

            bool ok = Win32.Minimize(w.Hwnd);
            _handled[w.Hwnd] = ok ? DateTime.MaxValue : now;
            _firstSeen.Remove(w.Hwnd);
            _host.Log(ok ? LogLevel.Auto : LogLevel.Warn,
                ok ? "已最小化遮挡窗口" : "遮挡窗口最小化失败",
                $"{w.Proc} · {Trunc(w.Title, 60)}" + (ok ? "" : "（可能是提权进程 UIPI，或窗口不允许最小化）"));
        }

        _known.Clear();
        foreach (var h in current) _known.Add(h);
    }

    // ================= 手动切出 / 本局临时白名单 =================

    private sealed class SessionEntry
    {
        public IntPtr Hwnd;
        public uint Pid;
        public string Class = "";
        public string Title = "";

        /// <summary>
        /// 句柄优先；窗口重建后句柄变了，用「同进程 + 同类名（+ 同标题）」兜底。
        /// 无标题窗口省略标题比较 —— 否则这类窗口重启后临时白名单会失效。
        /// </summary>
        public bool Matches(Win32.WindowInfo w) =>
            w.Hwnd == Hwnd ||
            (w.Pid == Pid && Class.Length > 0 &&
             string.Equals(w.Class, Class, StringComparison.Ordinal) &&
             (Title.Length == 0 || string.Equals(w.Title, Title, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 前台还在不在游戏里。桌面/任务栏/输入法这类系统窗口不算「切出」——
    /// 全屏游戏偶尔会把前台交给桌面，误判成切出会让守护一整局都不生效。
    /// </summary>
    private bool UserInGame(IntPtr game, uint gamePid, out IntPtr away)
    {
        away = IntPtr.Zero;
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;          // 锁屏 / 无前台：保守暂停
        if (fg == game) return true;

        var w = Win32.Inspect(fg);
        if (w is null) return false;
        if (gamePid != 0 && w.Pid == gamePid) return true;
        if (ExcludedProcs.Contains(w.Proc) || ExcludedClasses.Contains(w.Class)) return true;
        if ((w.ExStyle & Win32.WS_EX_TOOLWINDOW) != 0) return true;

        away = fg;
        return false;
    }

    /// <summary>累计「手动切进某窗口」的停留时间；够 dwellMs 就记进本局临时白名单。返回是否刚切进来。</summary>
    private bool TrackAway(IntPtr hwnd, DateTime now, int dwellMs)
    {
        if (hwnd == IntPtr.Zero) { ResetAway(); return false; }

        if (hwnd != _awayHwnd)
        {
            _awayHwnd = hwnd;
            _awaySince = now;
            return true;                                  // 换了个窗口，重新计时
        }
        if (_awaySince == DateTime.MinValue) { _awaySince = now; return false; }
        if (_awaySince == DateTime.MaxValue) return false; // 该窗口已经加过白名单
        if ((now - _awaySince).TotalMilliseconds < dwellMs) return false;
        if (SessionAlreadyAdded(hwnd)) { _awaySince = DateTime.MaxValue; return false; }

        var w = Win32.Inspect(hwnd);
        if (w is null) return false;
        _sessionWhitelist.Add(new SessionEntry { Hwnd = hwnd, Pid = w.Pid, Class = w.Class, Title = w.Title });
        _sessionCount = _sessionWhitelist.Count;
        _awaySince = DateTime.MaxValue;
        SyncCard();
        _host.Log(LogLevel.Info, "已加入本局临时白名单",
            $"手动切出停留 ≥{dwellMs}ms：{w.Proc} · {Trunc(w.Title, 60)}（本局有效，换局自动清空）");
        return false;
    }

    private void ResetAway()
    {
        _awayHwnd = IntPtr.Zero;
        _awaySince = DateTime.MinValue;
    }

    private bool SessionAlreadyAdded(IntPtr hwnd) => _sessionWhitelist.Any(e => e.Hwnd == hwnd);

    private bool SessionHit(Win32.WindowInfo w) => _sessionWhitelist.Any(e => e.Matches(w));

    // ================= 过滤 =================

    /// <summary>
    /// 内置排除不是白名单，是「动了一定出错」的窗口：工具箱自己、游戏/客户端本体、系统外壳。
    /// 这些不开放配置；用户白名单请写在 settings 的 whitelist 里。
    /// </summary>
    private static readonly HashSet<string> ExcludedProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "league of legends", "leagueclientux", "leagueclient", "riotclientservices", "riotclientux",
        "explorer", "dwm", "shellexperiencehost", "startmenuexperiencehost", "searchhost",
        "textinputhost", "applicationframehost", "runtimebroker", "taskhostw", "conhost",
        "lockapp", "logonui", "winlogon", "csrss", "fontdrvhost", "audiodg",
    };

    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "Windows.UI.Core.CoreWindow", "NotifyIconOverflowWindow", "TaskListThumbnailWnd",
        "TaskSwitcherWnd", "MultitaskingViewFrame", "ForegroundStaging", "XamlExplorerHostIslandWindow",
    };

    private bool IsCandidate(Win32.WindowInfo w, Cfg cfg, int ownPid)
    {
        if (w.Pid == (uint)ownPid) return false;        // 工具箱主窗 + 评估窗 + 所有自建窗
        if (w.Proc.Length == 0) return false;           // 拿不到进程名，宁可放过不动
        if (ExcludedProcs.Contains(w.Proc)) return false;
        if (ExcludedClasses.Contains(w.Class)) return false;
        if ((w.ExStyle & Win32.WS_EX_TOOLWINDOW) != 0) return false;   // 输入法候选 / OSD / 工具条
        if (w.Rect.Width < 80 || w.Rect.Height < 50) return false;      // 细条浮标不算「弹窗」
        if (WhitelistHit(w, cfg.Whitelist)) return false;                // 长期白名单
        if (SessionHit(w)) return false;                                 // 本局临时白名单
        return true;
    }

    /// <summary>长期白名单：进程名 / 窗口标题 / 窗口类名，任一「包含」即放行（忽略大小写）。</summary>
    private static bool WhitelistHit(Win32.WindowInfo w, string[] rules)
    {
        foreach (var r in rules)
        {
            if (w.Proc.IndexOf(r, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (w.Title.IndexOf(r, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (w.Class.IndexOf(r, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    // ================= 小工具 =================

    private static bool SameRect(Win32.RECT a, Win32.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private static string Trunc(string s, int max) =>
        string.IsNullOrEmpty(s) ? "(无标题)" : (s.Length <= max ? s : s.Substring(0, max) + "…");

    private void ClearOverlayState()
    {
        _baselineReady = false;
        _known.Clear();
        _firstSeen.Clear();
        _handled.Clear();
    }

    private void ClearAll()
    {
        _gameHwnd = IntPtr.Zero;
        _hasGameRect = false;
        _stableTicks = 0;
        ResetAway();
        if (_sessionWhitelist.Count > 0)
        {
            _sessionWhitelist.Clear();
            _sessionCount = 0;
            SyncCard();                 // 换局 / 关开开关 / 改设置 → 本局临时白名单作废
        }
        ClearOverlayState();
    }

    private void NoteOnce(string text)
    {
        var now = DateTime.UtcNow;
        if (_lastNote == text && (now - _lastNoteAt).TotalSeconds < 30) return;
        _lastNote = text;
        _lastNoteAt = now;
        _host.Log(LogLevel.Info, text);
    }

    private void ThrottledError(Exception ex)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastErrAt).TotalSeconds < 30) return;
        _lastErrAt = now;
        _host.Log(LogLevel.Warn, "弹窗守护：扫描出错", ex.Message);
    }
}
