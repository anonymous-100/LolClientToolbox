using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LolClientToolbox.Contracts;

namespace SidePlugin;

/// <summary>
/// 队伍阵营 —— 选人（BP）阶段一出现会话就判定我方在下方（蓝）还是上方（红）。
///
/// 【为什么要在 BP 就出结果】阵容/路线/对线判断都要用到"我是哪边"，等进游戏就晚了；
/// 选人会话自带的 team 字段在会话创建那一刻就有，不必等锁定英雄。
///
/// 【数据来源，按优先级】
///   A（主）GET /lol-champ-select/v1/session
///       → myTeam[] 里 cellId == localPlayerCellId 的那一项的 team 字段。
///       约定 team=1 蓝方（下方）、team=2 红方（上方）。会话一创建就可读。
///   B（兜底）GET /lol-gameflow/v1/session → gameData.teamOne / teamTwo（summonerId 数组）
///       + GET /lol-summoner/v1/current-summoner 拿自己的 summonerId 做比对。
///       A 拿不到 team 字段时（版本差异）才走这条。
///
/// 【未验证说明】2026-11-29 开发时本机客户端未运行，A/B 两条都**没有真机测过**。
/// 因此：① 判定依据全部写进日志（team 原值 / 来源 / cellId），第一次实战一条日志就能核对；
///      ② 留 team1IsBlue 设置开关，万一国服 team 编号与蓝红相反，用户关掉即可纠正，不用改代码。
///
/// 【线程】WS 事件 / tick / 阶段回调都在后台线程；卡片方法本身线程安全，无需 marshal。
/// </summary>
public sealed class SidePlugin : ILolPlugin, ISettingsChangedAware, ISelfTestAware
{
    private const string ChampSelectPath = "/lol-champ-select/v1/session";
    private const string GameflowPath = "/lol-gameflow/v1/session";
    private const string CurrentSummonerPath = "/lol-summoner/v1/current-summoner";

    /// <summary>同一时间只允许一个查询在跑；WS 在 BP 阶段会连着推很多事件。</summary>
    private const int ThrottleMs = 1200;

    private IPluginHost _host = null!;
    private IPluginSettings _settings = null!;
    private ICard _card = null!;

    private int _busy;                 // 0 空闲 / 1 查询中（Interlocked；不用 SemaphoreSlim，卸载时不必 Dispose）
    private long _lastQueryAt;         // Environment.TickCount64
    private long _lastWarnAt;
    private bool _stopped;
    private bool _loggedWaiting;       // 「还没进选人」只记一次，免得每 8 秒刷一行
    private bool _team1IsBlue = true;
    private string _shownLabel = "";   // 同一结果只落一条日志

    public string Id => "side";
    public string Name => "队伍阵营";

    public void Init(IPluginHost host, IPluginSettings settings)
    {
        _host = host;
        _settings = settings;
        _team1IsBlue = settings.Get("team1IsBlue", true);

        _card = host.RegisterCard(Name, "BP 阶段判断我方在上方还是下方", showAuto: false)!;
        _card.Clicked += () => { _ = RefreshAsync("点击", force: true); };

        host.OnPhaseChanged(OnPhase);
        host.OnTick(snapshot => { _ = RefreshAsync("tick"); });
        host.Subscribe(ChampSelectPath, evt => { _ = RefreshAsync("会话事件"); });

        _host.Log(LogLevel.Auto, "队伍阵营插件已加载", "选人会话一出现就判定，不等锁定");
    }

    public void Start()
    {
        // 开屏就在选人里（或刚被热加载进正在进行的 BP）时，OnPhase 不会触发，这里补一次。
        _ = RefreshAsync("启动", force: true);
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _host.Log(LogLevel.Auto, "队伍阵营插件已停止");
    }

    public void OnSettingsChanged()
    {
        _team1IsBlue = _settings.Get("team1IsBlue", true);
        _shownLabel = "";
        _ = RefreshAsync("设置变更", force: true);
    }

    public void OnSelfTest()
    {
        // --selftest 只验证"徽标能不能把这句话画下"，不是真实数据。
        _card.SetResult(true, "蓝方 · 下方");
        _host.Log(LogLevel.Info, "自测：阵营卡片按样例渲染（非真实数据）");
    }

    private void OnPhase(string phase)
    {
        if (phase == "ChampSelect")
        {
            _loggedWaiting = false;
            _ = RefreshAsync("阶段 ChampSelect", force: true);
        }
        else if (phase == "GameStart")
        {
            // 进游戏这一刻保留最后结果，用户还能瞄一眼确认没判错。
            _ = RefreshAsync("阶段 GameStart");
        }
    }

    // ---------------- 主流程 ----------------

    private async Task RefreshAsync(string reason, bool force = false)
    {
        if (_stopped) return;

        var now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _lastQueryAt) < ThrottleMs) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;

        try
        {
            Interlocked.Exchange(ref _lastQueryAt, now);

            var (status, body) = await _host.GetAsync(ChampSelectPath).ConfigureAwait(false);
            if (_stopped) return;

            if (status == 200)
            {
                var (team, evidence) = ParseChampSelect(body);
                if (team != 0)
                {
                    Show(team, evidence, reason);
                    return;
                }
                WarnThrottled("选人会话里没读到阵营字段", evidence + " · 改用 gameflow 兜底");
            }
            else if (status != 404 && status != -1)
            {
                WarnThrottled("读取选人会话失败", $"HTTP {status}");
            }

            var (gTeam, gEvidence) = await ReadGameflowSideAsync().ConfigureAwait(false);
            if (_stopped) return;

            if (gTeam != 0)
            {
                Show(gTeam, gEvidence, reason);
                return;
            }

            if (status == 404 && !_loggedWaiting)
            {
                _loggedWaiting = true;
                _host.Log(LogLevel.Info, "还没进选人阶段", "选人会话出现时会自动判定");
            }
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Error, "阵营判定异常", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>把判定结果落到卡片与日志上。team 是原始值（1/2），映射由 team1IsBlue 决定。</summary>
    private void Show(int team, string evidence, string reason)
    {
        bool blue = (team == 1) == _team1IsBlue;
        string label = blue ? "蓝方 · 下方" : "红方 · 上方";

        if (_shownLabel != label)
        {
            _shownLabel = label;
            _host.Log(LogLevel.Auto, $"本次阵营：{label}", $"{evidence} · 触发={reason}");
            _host.SetStatus($"● 阵营：{label}");
        }

        // 不调 Restore()：这是常驻读数，不是"执行一次"的结果。下次判定变了会覆盖。
        _card.SetResult(true, label);
    }

    private void WarnThrottled(string message, string note)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastWarnAt) < 30_000) return;
        Interlocked.Exchange(ref _lastWarnAt, now);
        _host.Log(LogLevel.Warn, message, note);
    }

    // ---------------- 解析 ----------------

    /// <summary>从选人会话里取自己的 team。返回 0 表示没读到（附原因）。</summary>
    private static (int Team, string Evidence) ParseChampSelect(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("myTeam", out var myTeam) || myTeam.ValueKind != JsonValueKind.Array)
                return (0, "myTeam 缺失");

            int localCell = root.TryGetProperty("localPlayerCellId", out var lc) && lc.TryGetInt32(out var cell)
                ? cell
                : int.MinValue;

            foreach (var player in myTeam.EnumerateArray())
            {
                if (!player.TryGetProperty("cellId", out var cellProp) || !cellProp.TryGetInt32(out var c)) continue;
                if (c != localCell) continue;

                if (!player.TryGetProperty("team", out var teamProp) || !teamProp.TryGetInt32(out var team))
                    return (0, $"找到自己（cell={c}）但没有 team 字段");

                string position = player.TryGetProperty("assignedPosition", out var ap)
                    ? ap.GetString() ?? ""
                    : "";
                return (team, $"team={team} · cell={c} · 位置={(position.Length > 0 ? position : "未分配")} · 来源 champ-select");
            }

            return (0, $"myTeam 里找不到 cellId={localCell} 的自己");
        }
        catch (JsonException ex)
        {
            return (0, "选人会话 JSON 解析失败：" + ex.Message);
        }
    }

    /// <summary>兜底：从 gameflow 的 teamOne/teamTwo 里找自己的 summonerId。返回 0 表示没读到。</summary>
    private async Task<(int Team, string Evidence)> ReadGameflowSideAsync()
    {
        var (status, body) = await _host.GetAsync(GameflowPath).ConfigureAwait(false);
        if (status != 200) return (0, $"gameflow HTTP {status}");

        long[] one, two;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("gameData", out var gameData)) return (0, "gameData 缺失");
            one = ReadIdArray(gameData, "teamOne");
            two = ReadIdArray(gameData, "teamTwo");
        }
        catch (JsonException ex)
        {
            return (0, "gameflow JSON 解析失败：" + ex.Message);
        }
        if (one.Length == 0 && two.Length == 0) return (0, "teamOne / teamTwo 都为空");

        long me;
        var (cs, cb) = await _host.GetAsync(CurrentSummonerPath).ConfigureAwait(false);
        if (cs != 200) return (0, $"current-summoner HTTP {cs}");
        try
        {
            using var doc = JsonDocument.Parse(cb);
            if (!doc.RootElement.TryGetProperty("summonerId", out var sid) || !TryReadLong(sid, out me))
                return (0, "current-summoner 里没有 summonerId");
        }
        catch (JsonException ex)
        {
            return (0, "current-summoner JSON 解析失败：" + ex.Message);
        }

        if (Array.IndexOf(one, me) >= 0) return (1, $"teamOne 含我（summonerId={me}） · 来源 gameflow");
        if (Array.IndexOf(two, me) >= 0) return (2, $"teamTwo 含我（summonerId={me}） · 来源 gameflow");
        return (0, $"teamOne / teamTwo 都不含我（summonerId={me}）");
    }

    private static long[] ReadIdArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return Array.Empty<long>();
        var list = new System.Collections.Generic.List<long>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (TryReadLong(item, out var id)) list.Add(id);
        }
        return list.ToArray();
    }

    /// <summary>LCU 的数字字段可能是 number 也可能是 string（历史版本不一致），两种都认。</summary>
    private static bool TryReadLong(JsonElement el, out long value)
    {
        value = 0;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetInt64(out value);
        if (el.ValueKind == JsonValueKind.String) return long.TryParse(el.GetString(), out value);
        return false;
    }
}
