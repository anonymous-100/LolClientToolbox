using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LolClientToolbox.Contracts;
using LolClientToolbox.Plugins;

namespace LolClientToolbox;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // 必须在创建任何窗口之前调用，否则高分屏上会被系统拉伸放大 → 发虚模糊
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // 隐藏的自测入口（不依赖屏幕前台，游戏全屏盖住也能截，用户看不到）：
        //   --selftest <png>            主窗口离屏自渲染
        //   --selftest-settings <png默认> <png展开1> [png展开2] [png展开3]
        //                               设置窗离屏自渲染：默认态一张；展开开发者选项后
        //                               分段滚着截（离屏窗口高度会被系统钳制，一张截不完）
        //                               （插件设置 schema 的通用渲染必须定期用这个验）
        string? shotPath = args.Length >= 2 && args[0] == "--selftest" ? args[1] : null;
        string? settingsShot = args.Length >= 2 && args[0] == "--selftest-settings" ? args[1] : null;
        var settingsDevShots = args.Length >= 3 && args[0] == "--selftest-settings"
            ? args.Skip(2).ToArray() : Array.Empty<string>();
        // 热插拔自动化验收：--hotplug-test <报告.md>
        // 需要配合环境变量 LCT_PLUGINS_DIR（空插件目录）与 LCT_HOTPLUG_FIXTURE（夹具根）。
        string? hotplugReport = args.Length >= 2 && args[0] == "--hotplug-test" ? args[1] : null;
        // 插件兼容性/卸载审计：--plugin-audit <报告.md>（对真实插件目录逐个重载，检查僵尸）
        string? pluginAudit = args.Length >= 2 && args[0] == "--plugin-audit" ? args[1] : null;
        // 插件管理窗离屏截图：--selftest-plugins <png>
        string? pluginsShot = args.Length >= 2 && args[0] == "--selftest-plugins" ? args[1] : null;
        Application.Run(new MainForm(shotPath, settingsShot, settingsDevShots,
            hotplugReport, pluginAudit, pluginsShot));
    }
}

/// <summary>
/// 主窗体 = 纯宿主外壳：状态面板、日志、设置窗、插件加载与扇出。
///
/// 自 v23 起**不含任何功能逻辑** —— 窗口修复、跳过卡结算、热重载、接收对局
/// 全部是 plugins/ 目录下的插件（见 PluginHost.cs 与「插件开发手册.md」）。
/// 宿主的职责只有：连客户端、采状态、画界面、把事件发给插件。
/// </summary>
internal sealed class MainForm : Form, IPluginHost
{
    private const int TitleBarH = 33;

    private readonly Label _status;
    private readonly Label _output;
    private readonly Label _hint;
    private readonly string? _selftestShot;
    private readonly string? _settingsShot;
    private readonly string[] _settingsDevShots;
    /// <summary>--hotplug-test 的报告输出路径；非空表示当前进程只做热插拔验收。</summary>
    private readonly string? _hotplugReport;
    /// <summary>--plugin-audit 的报告输出路径；非空表示对真实插件目录做逐插件重载审计。</summary>
    private readonly string? _pluginAudit;
    /// <summary>插件管理窗离屏截图路径。</summary>
    private readonly string? _pluginsShot;
    private PluginsForm? _pluginsForm;

    // ---------- 自绘标题栏 ----------
    private Panel _titleBar = null!;
    private Rectangle _btnMin = Rectangle.Empty;
    private Rectangle _btnClose = Rectangle.Empty;
    private bool _minHover, _closeHover;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    private readonly Label _stConn;
    private readonly Label _stConnDot;
    private bool _clientUp;
    private string _subText = "";
    private readonly Label _stPhaseBig;
    private readonly Label _stMinor;
    private readonly DateTime _appStart = DateTime.Now;   // 用于「已运行」累计时长
    private readonly Label _stDiag;
    private readonly Panel _statusPanel;
    private readonly LogList _log;
    private Panel? _logHost;   // 日志面板：算「最多能显示几行」时要它的高度
    private readonly ToolTip _tip = new();
    private LcuWatcher? _watcher;

    // 插件申请的辅助窗口（战绩窗口那种）：宿主只负责摆到右侧和跟随移动
    private readonly List<(IntPtr Hwnd, int W, int H)> _auxWindows = new();

    private readonly Settings _settings;
    private readonly LcuClient _lcu = new();
    private readonly PluginManager _plugins;

    private CancellationTokenSource _cts = new();
    private readonly string _logPath;

    // —— 结构化日志用：只记「变化的部分」，并顺带算出上一阶段停留了多久 ——
    private DateTime _phaseEnteredAt = DateTime.MinValue;
    private string _prevClient = "";
    private string _prevEog = "";
    private string _prevWindow = "";
    private string _prevErr = "";
    private string _lastPhase = "";
    private ClientSnapshot? _lastCs;

    /// <summary>卡片容器（Dock.Fill 占满剩余空间，网格的格子铺在里面）。</summary>
    private Panel? _cardsHost;
    private const int CardGap = 8;

    /// <summary>正在被长按拖动的那张卡。</summary>
    private CardAdapter? _dragSrc;

    // —— 当前网格：拖动落点判定全靠这几个 ——
    /// <summary>索引＝格子序号，null＝空格。</summary>
    private List<CardAdapter?> _grid = new();
    private int _gridCols;
    private int _gridCells;
    private int _gridCardW;
    /// <summary>拖动中鼠标悬停的格子序号（-1 = 没落在格子上）。</summary>
    private int _dropCell = -1;

    /// <summary>窗口尺寸变化后重算网格的防抖（拖窗口时别狂算）。</summary>
    private readonly System.Windows.Forms.Timer _relayoutDebounce = new() { Interval = 80 };

    private static readonly string AppDirectory =
        Path.GetDirectoryName(Environment.ProcessPath ?? Application.ExecutablePath) ?? AppContext.BaseDirectory;

    /// <summary>
    /// 插件目录。默认 exe 同级的 plugins/；自测/多实例场景可用环境变量 LCT_PLUGINS_DIR 覆盖
    /// （热插拔自动化验收就是靠它把插件目录指到临时目录，不污染真实环境）。
    /// </summary>
    private static readonly string PluginsRoot =
        Environment.GetEnvironmentVariable("LCT_PLUGINS_DIR") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(AppDirectory, "plugins");

    // 颜色统一取自 Theme（T），不在界面代码里临时调色
    private static readonly Color Bg = T.BgBase;
    private static readonly Color PanelBg = T.BgRaised;
    private static readonly Color TextMain = T.TxPrimary;
    private static readonly Color TextDim = T.TxTertiary;

    public MainForm(string? selftestShot = null, string? settingsShot = null,
                    string[]? settingsDevShots = null, string? hotplugReport = null,
                    string? pluginAudit = null, string? pluginsShot = null)
    {
        _selftestShot = selftestShot;
        _settingsShot = settingsShot;
        _settingsDevShots = settingsDevShots ?? Array.Empty<string>();
        _hotplugReport = hotplugReport;
        _pluginAudit = pluginAudit;
        _pluginsShot = pluginsShot;
        _logPath = Path.Combine(AppDirectory, "采样日志.txt");
        _settings = Settings.Load(AppDirectory);
        _lcu.ClientPathHint = _settings.ClientPathHint;
        _lcu.Cfg = _settings;
        _plugins = new PluginManager(this, (lvl, msg, note) => Log(MapKind(lvl), msg, note), PluginsRoot);

        Text = "LOL 客户端工具箱";
        // 自测模式把窗口画到屏幕外：截图依然真实（窗口已实际创建并布局），
        // 但用户看不到 —— 不会像之前那样反复弹窗打扰人
        if (selftestShot is not null || settingsShot is not null || hotplugReport is not null
            || pluginAudit is not null || pluginsShot is not null)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-3000, -3000);
            ShowInTaskbar = false;
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
        }
        // 标题栏自己画：系统标题栏在部分 Win10/Win11 上无法强制暗色
        // （DWM 属性 20 时灵时不灵），而它是整个窗口里最亮的一块，和暗色界面冲突。
        // 自绘之后颜色完全可控，预览和实际也才真正对得上。
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = true;
        // 功能变多后单列放不下，窗口加宽到 900，卡片改两列（见下方卡片区）
        ClientSize = new Size(900, 780 + TitleBarH);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Bg;
        Font = T.Body();
        DoubleBuffered = true;
        Icon = SystemIcons.Application;

        // ---------- 客户端状态面板 ----------
        // 三层：① 连接状态 ② 当前阶段（大字号）③ 次要信息。
        // 诊断是排障用的，默认收起，出问题才展开。
        // 高度固定 132：诊断行常驻占位（没内容就是空行），不再出现 132↔150 的抖动
        _statusPanel = new Panel
        {
            Dock = DockStyle.Top, Height = 132, BackColor = PanelBg,
            Padding = new Padding(T.PadOuter, 12, T.PadOuter, 12),
        };

        // 第一行：左边是连接状态，右边是设置。同行放，不再单独给它一整行。
        var connRow = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = PanelBg };
        _stConn = new Label
        {
            Text = "客户端 检测中…", AutoSize = true, Dock = DockStyle.Left,
            ForeColor = T.TxTertiary, Font = T.Meta(),
            Padding = new Padding(4, 6, 0, 0),
        };
        _stConnDot = new Label
        {
            Text = "●", AutoSize = true, Dock = DockStyle.Left,
            ForeColor = T.TxDisabled, Font = T.Meta(),
            Padding = new Padding(0, 6, 0, 0),
        };
        // Dock 从集合末尾往回停靠：最右边的要先 Add 才会落在最左边，
        // 而最右边的设置按钮反而要最后 Add（最先贴住右缘）。
        var btnSettings = MakeGhostButton("设置", 72, 28);
        btnSettings.Click += (_, _) => OpenSettings();
        var btnPlugins = MakeGhostButton("插件", 72, 28);
        btnPlugins.Click += (_, _) => OpenPluginsManager();
        _tip.SetToolTip(btnPlugins, "插件管理：运行中新增 / 重载 / 停用插件，不用重启");
        connRow.Controls.Add(_stConn);
        connRow.Controls.Add(_stConnDot);
        connRow.Controls.Add(btnSettings);
        connRow.Controls.Add(btnPlugins);

        _stPhaseBig = new Label
        {
            Text = "—", AutoSize = false, Dock = DockStyle.Top, Height = 36,
            ForeColor = TextMain, BackColor = PanelBg,
            Font = T.Display(),
        };
        // 原始英文阶段名不再单独占一行（它和中文重复），改成鼠标悬停时看
        _tip.SetToolTip(_stPhaseBig, "把鼠标停在这里可以看到接口返回的原始阶段名");

        _stMinor = new Label
        {
            Text = "窗口 — ｜ 已运行 —",
            AutoSize = false, Dock = DockStyle.Top, Height = 18,
            ForeColor = T.TxTertiary, BackColor = PanelBg,
            Font = T.Meta(),
        };
        _stDiag = new Label
        {
            Text = "", AutoSize = false, Dock = DockStyle.Top, Height = 18,
            ForeColor = T.TxTertiary, BackColor = PanelBg,
            Font = T.Meta(),
        };

        _statusPanel.Controls.Add(_stDiag);
        _statusPanel.Controls.Add(_stMinor);
        _statusPanel.Controls.Add(_stPhaseBig);
        _statusPanel.Controls.Add(connRow);

        // ---------- 运行日志：默认 4 行，行数可配 ----------
        // 只在「有东西变了」时记一行，并标出上一阶段停留多久。
        //
        // 日志是「看一眼最近几条」的东西，不该跟卡片抢空间，所以行数写死成设置项
        // （默认 4 行，设置里能调）。面板本身 Fill 撑到状态栏，但只渲染 N 行 ——
        // 这样卡片区高度变了，日志不会跟着变长变短。
        var logPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Bg, Padding = new Padding(T.PadOuter, 0, T.PadOuter, 0),
        };
        _logHost = logPanel;
        var logHead = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Bg };
        var logTitle = new Label
        {
            Text = "运行日志 · 仅记录变化", AutoSize = true, Dock = DockStyle.Left,
            ForeColor = T.TxTertiary, Font = T.Section(), Padding = new Padding(0, 3, 0, 0),
        };
        var logNote = new Label
        {
            Text = "右列＝上一阶段停留时长", AutoSize = true, Dock = DockStyle.Right,
            ForeColor = T.TxTertiary, Font = T.Meta(), Padding = new Padding(0, 3, 0, 0),
        };
        logHead.Controls.Add(logNote);
        logHead.Controls.Add(logTitle);
        // 日志行数可配（设置 → 卡片区布局下方），默认 4 行。
        // 高度自己定、Dock=Top：面板剩下多少高度都只渲染这么多行，不会因为窗口高就变长。
        _log = new LogList
        {
            Dock = DockStyle.Top,
            Height = T.LogRowH * Math.Clamp(_settings.LogRows, 1, 20),
        };
        logPanel.Controls.Add(_log);
        logPanel.Controls.Add(logHead);
        // 卡片区高度一变（改列数/行数/装插件），窗口一变，可用高度就变了 —— 重算日志能放几行
        logPanel.SizeChanged += (_, _) => ApplyLogRows();

        // ---------- 卡片区：网格布局 ----------
        // 卡片由各插件在 Init 里 RegisterCard 注册，顺序由 config.json 的 CardOrder 决定。
        // 高度**按网格算**（行数 × 卡高 + 上下留白），不是 Fill ——
        // Fill 的话卡片区会把窗口撑满，卡片底下就多出一大片背景色，
        // 看起来像「卡片和日志之间空了一大块」（2026-10-28 用户反馈）。
        // 高度由 RelayoutCards 按行数设置；AutoScroll 关闭：一屏就那几行，不需要滚。
        _cardsHost = new Panel
        {
            Dock = DockStyle.Top,
            AutoScroll = false,
            BackColor = Bg, Padding = new Padding(0),
        };

        // 网格线**只在拖动时**出现（常态一片干净，不画任何框）：
        //   拖动中 —— 每个格子描淡虚线，告诉你「能落在哪些位置」；
        //   鼠标所在格 —— 金色实线，表示「松手就放这儿」。
        // 有卡的格子由卡片自己盖住（并自己描金边），所以这里画了也只会露在空格上。
        _cardsHost.Paint += (_, e) =>
        {
            if (_dragSrc is null || _gridCols <= 0 || _grid.Count == 0) return;

            using (var dash = new Pen(T.BdSubtle, 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                for (int i = 0; i < _grid.Count; i++)
                {
                    if (i == _dropCell) continue;        // 选中格单独画实线，避免两层叠在一起
                    e.Graphics.DrawRectangle(dash, CellRect(i));
                }

            if (_dropCell >= 0 && _dropCell < _grid.Count)
            {
                using var solid = new Pen(T.Accent, 2f);
                e.Graphics.DrawRectangle(solid, CellRect(_dropCell));
            }
        };

        // 窗口大小变了 → 能塞几行会变 → 网格得重算。
        // 80ms 防抖：拖窗口边框时尺寸事件很密，每次都重排会卡。
        _relayoutDebounce.Tick += (_, _) => { _relayoutDebounce.Stop(); RelayoutCards(); };
        _cardsHost.SizeChanged += (_, _) => { _relayoutDebounce.Stop(); _relayoutDebounce.Start(); };

        // 加载插件（Init 里会 RegisterCard，所以必须晚于 _log 创建）。
        // 先把程序目录写进日志：仓库里可能同时存在 .dev / .dev-new / dist 好几份构建，
        // 跑错实例时「功能明明写了却不生效」极难排查（2026-10-25 就踩过一次）。
        Log(LogKind.Info, "启动", $"程序目录 {AppDirectory}");
        Log(LogKind.Info, "启动", $"插件目录 {PluginsRoot}");
        _plugins.LoadInitial(_settings.DisabledPlugins);
        _plugins.Changed += OnPluginsChanged;

        RelayoutCards();
        ApplyLogRows();     // 卡片区高度定了才知道日志能放几行

        // ---------- 底部 ----------
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 76, BackColor = PanelBg, Padding = new Padding(T.PadOuter, 8, T.PadOuter, 8) };

        _status = new Label
        {
            Text = "就绪 · 点卡片立即执行，或打开卡片右侧的开关",
            AutoSize = false, Dock = DockStyle.Top, Height = 22,
            ForeColor = TextMain, Font = T.BodyBold(),
        };
        // 原来挂在标题下面的使用说明，挪到这里
        var guide = new Label
        {
            Text = "点卡片＝执行一次 ｜ 右侧开关＝交给程序长期盯着",
            AutoSize = false, Dock = DockStyle.Top, Height = 20,
            ForeColor = TextDim, Font = T.Meta(),
        };
        // 第三行做成左右结构：左边「插件：N 个已加载」，右边「导出日志」
        var engineRow = new Panel { Dock = DockStyle.Top, Height = 18, BackColor = PanelBg };
        _output = new Label
        {
            Text = $"插件：{_plugins.ActiveCount} 个已加载 · 管理",
            AutoSize = true, Dock = DockStyle.Left, Height = 18,
            ForeColor = TextDim, Font = T.Meta(), Cursor = Cursors.Hand,
        };
        // 点底部这行就打开插件管理（新增/重载/停用都在那儿）
        _output.Click += (_, _) => OpenPluginsManager();
        _output.MouseEnter += (_, _) => _output.ForeColor = T.TxSecondary;
        _output.MouseLeave += (_, _) => _output.ForeColor = TextDim;
        _tip.SetToolTip(_output, "点这里打开插件管理：启用/停用、重载、打开目录");
        var btnExport = new Label
        {
            Text = "导出日志", AutoSize = true, Dock = DockStyle.Right, Height = 18,
            ForeColor = T.TxTertiary, Font = T.Meta(),
            TextAlign = ContentAlignment.MiddleRight, Cursor = Cursors.Hand,
        };
        btnExport.Click += (_, _) => ExportLog();
        btnExport.MouseEnter += (_, _) => btnExport.ForeColor = T.TxPrimary;
        btnExport.MouseLeave += (_, _) => btnExport.ForeColor = T.TxTertiary;
        // Fill 的 Label 先 Add 才能拿到剩余宽度，右对齐的按钮后 Add 才贴住右缘
        engineRow.Controls.Add(_output);
        engineRow.Controls.Add(btnExport);
        _hint = new Label
        {
            AutoSize = false, Dock = DockStyle.Top, Height = 20, Visible = false,
            ForeColor = T.TxTertiary, Font = T.Meta(),
        };
        footer.Controls.Add(_hint);
        footer.Controls.Add(engineRow);
        footer.Controls.Add(guide);
        footer.Controls.Add(_status);

        // Dock 是从后往前沿 z-order 停靠的，所以 Fill 的日志必须最先 Add 才能拿到剩余空间
        // 标题栏：一条暗条 + 文字 + 右上角最小化/关闭
        _titleBar = new Panel { Dock = DockStyle.Top, Height = TitleBarH, BackColor = T.BgBase };
        _titleBar.Paint += TitleBar_Paint;
        _titleBar.MouseDown += TitleBar_MouseDown;
        _titleBar.MouseMove += TitleBar_MouseMove;
        // 插件申请的辅助窗口跟着主窗口一起动（战绩窗口那种）
        LocationChanged += (_, _) => RepositionAuxWindows();
        _titleBar.MouseLeave += (_, _) =>
        {
            if (_minHover || _closeHover) { _minHover = _closeHover = false; _titleBar.Invalidate(); }
        };

        // Dock 从集合末尾往回停靠：标题栏最后 Add 才会贴在最顶上
        // 注意顺序：Dock 是按「后加的先占位」处理的，所以 Fill 的卡片区必须**最先添加**，
        // 才能最后处理、拿到前面所有 Top/Bottom 分完之后的剩余空间。
        // Dock 的排版顺序是「后加的控件先占位」，所以 Fill 的日志区要先加、
        // 最后才轮到它吃剩余空间；卡片区是 Top，加在后面就能紧贴标题栏。
        Controls.Add(logPanel);
        Controls.Add(_cardsHost);
        Controls.Add(_statusPanel);
        Controls.Add(footer);
        Controls.Add(_titleBar);

        // 无边框窗口借这一条拿回系统阴影
        Shown += (_, _) =>
        {
            // 标题栏暗色必须等窗口可见之后再设一次：句柄刚创建时设会被丢掉
            T.DarkTitle(this);

            // 「已运行」每秒刷一次：副行的窗口部分也一起刷，
            // 否则打开应用后时长卡在 0s 不动（状态指纹不变时不会触发刷新）
            var up = new System.Windows.Forms.Timer { Interval = 1000 };
            up.Tick += (_, _) =>
                _stMinor.Text = $"窗口 {WindowInfo.GetClientWindowRect()} ｜ 已运行 {FmtUptime(DateTime.Now - _appStart)}";
            up.Start();
            UpdateHint();
            ApplyPressStrength();

            // 插件全部就绪后再启动：先 StartAll（订阅/后台任务），再开采样和订阅。
            // 之后再打开目录监听 —— 运行中新放进来/换掉的插件会自动加载，不用重启。
            _plugins.StartAll();
            _plugins.StartWatching();
            if (pluginsShot is not null)
            {
                // 插件管理窗离屏截图：验证「运行中管理」界面不会因为动态列表而崩
                var t = new System.Windows.Forms.Timer { Interval = 700 };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    PluginsForm? f = null;
                    try
                    {
                        f = new PluginsForm(_plugins, _settings, AppDirectory)
                        {
                            StartPosition = FormStartPosition.Manual,
                            Location = new Point(-3000, -3000),
                            ShowInTaskbar = false,
                        };
                        f.Show();
                        var t2 = new System.Windows.Forms.Timer { Interval = 500 };
                        t2.Tick += (_, _) =>
                        {
                            t2.Stop();
                            try { ShootForm(f!, pluginsShot); } catch { }
                            f!.Close();
                            Close();
                        };
                        t2.Start();
                    }
                    catch
                    {
                        f?.Close();
                        Close();
                    }
                };
                t.Start();
            }
            if (selftestShot is not null)
            {
                // 自测模式：让插件把自动开关摆到「开」，截图才能核对金色那一态
                _plugins.NotifySelfTest();
            }
            _ = Task.Run(() => AutoLoop(_cts.Token));
            StartWatcher();

            if (_hotplugReport is not null) RunHotPlugTest();
            if (_pluginAudit is not null) RunPluginAudit();

            if (selftestShot is not null)
            {
                // 自测模式：等首帧稳定后自渲染存盘，再自动退出
                var t = new System.Windows.Forms.Timer { Interval = 800 };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    try
                    {
                        // 对 Form 调 DrawToBitmap 会连非客户区一起画，所以位图用含边框的整窗尺寸
                        using var bmp = new Bitmap(Width, Height);
                        DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
                        bmp.Save(selftestShot, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    catch { /* 存不了就算了，别挡退出 */ }
                    Close();
                };
                t.Start();
            }

            if (settingsShot is not null)
            {
                // 设置窗离屏渲染：默认态一张；展开「开发者选项」后分段滚着截。
                // 插件设置的 schema 通用渲染（分区/勾选/数字框/文本框/滑杆）全靠这个定期验证。
                var t = new System.Windows.Forms.Timer { Interval = 800 };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    Form? dlg = null;
                    try
                    {
                        // 测试专用：临时翻开开发者选项开关（仅内存，不落盘）——
                        // 否则按钮不可见，而 PerformClick 走 CanSelect，不可见时点了没反应
                        _settings.ShowDevOptions = true;
                        dlg = new SettingsForm(_settings, _plugins.PluginSections(),
                            cardCount: _plugins.Cards.Count, knownPlugins: _plugins.KnownPlugins);
                        dlg.StartPosition = FormStartPosition.Manual;
                        dlg.Location = new Point(-3000, -3000);
                        dlg.ShowInTaskbar = false;
                        dlg.Show();

                        var step2 = new System.Windows.Forms.Timer { Interval = 400 };
                        step2.Tick += (_, _) =>
                        {
                            step2.Stop();
                            try { ShootForm(dlg, settingsShot); } catch { }
                            if (_settingsDevShots.Length == 0) { dlg.Close(); Close(); return; }

                            var step3 = new System.Windows.Forms.Timer { Interval = 400 };
                            step3.Tick += (_, _) =>
                            {
                                step3.Stop();
                                try
                                {
                                    FindDevButton(dlg)?.PerformClick();   // 展开开发者选项
                                    dlg.PerformLayout();

                                    // 像素截图只作留证；真正的验证是下面的控件清单——
                                    // 每一行 schema 的标签、控件类型、当前值全部导进日志，
                                    // 比肉眼截图可靠（DrawToBitmap 还不认滚动偏移，截不全）
                                    if (_settingsDevShots.Length > 0)
                                        ShootForm(dlg, _settingsDevShots[0]);
                                    DumpSettingsForm(dlg);
                                    Log(LogKind.Info, "自测", "设置窗渲染：控件清单已入日志");
                                }
                                catch (Exception ex)
                                {
                                    Log(LogKind.Warn, "自测", "设置窗展开态验证失败：" + ex.Message);
                                }
                                dlg.Close();
                                Close();
                            };
                            step3.Start();
                        };
                        step2.Start();
                    }
                    catch
                    {
                        dlg?.Close();
                        Close();
                    }
                };
                t.Start();
            }
        };

        DpiChanged += (_, _) => UpdateHint();
        FormClosing += (_, _) =>
        {
            Log(LogKind.Info, "退出", "开始收尾（插件停止 → 断开客户端订阅）");
            LogClientLocaleBeforeExit();
            _cts.Cancel();
            _plugins.Shutdown();
            _plugins.StopWatching();
            _watcher?.Dispose();
            _lcu.Dispose();
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        T.DarkTitle(this);
    }

    /// <summary>
    /// 开发/排障用的隐藏入口：Ctrl+Shift+D 导出状态快照。
    /// 这是给排查问题的人用的，不是给用户的功能，所以界面上不放按钮。
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Shift | Keys.D))
        {
            _ = ExportSnapshot();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================= IPluginHost 实现 =================

    string IPluginHost.AppDirectory => AppDirectory;
    string IPluginHost.PluginsDirectory => PluginsRoot;
    bool IPluginHost.IsSelfTest => _selftestShot is not null;
    ClientSnapshot? IPluginHost.LastSnapshot => _lastCs;
    string IPluginHost.CurrentPhase => _lastPhase;
    bool IPluginHost.ClientRunning => _clientUp;

    // 注意：显式接口实现里不写默认值（写了也无效，调用方走接口时用契约里的默认值）
    void IPluginHost.Log(LogLevel level, string message, string note) =>
        Log(MapKind(level), message, note);

    void IPluginHost.SetStatus(string text, bool warn) =>
        SafeInvoke(this, () => SetStatus(text, warn));

    /// <summary>插件要回到 UI 线程就丢这里（BeginInvoke，不阻塞）。</summary>
    void IPluginHost.RunOnUiThread(Action action) => SafeInvoke(this, action);

    // 插件实际拿到的是 PluginInitContext（它带槽位，才能把卡片/订阅和插件对上号），
    // 宿主自己这条只是接口占位，真被调用就是 bug。
    ICard? IPluginHost.RegisterCard(string title, string desc, bool showAuto) =>
        throw new InvalidOperationException("RegisterCard 必须经由插件上下文调用");

    void IPluginHost.OnPhaseChanged(Action<string> handler) =>
        throw new InvalidOperationException("OnPhaseChanged 必须经由插件上下文调用");

    void IPluginHost.OnTick(Action<ClientSnapshot> handler) =>
        throw new InvalidOperationException("OnTick 必须经由插件上下文调用");

    void IPluginHost.Subscribe(string uri, Action<PluginEvent> handler) =>
        throw new InvalidOperationException("Subscribe 必须经由插件上下文调用");

    /// <summary>
    /// 插件拿不到 MainForm，这条事件由 PluginInitContext 实现（带槽位，卸载时能摘干净）。
    /// 这里留空实现只为满足接口。
    /// </summary>
    event Action? IPluginHost.PluginsChanged { add { } remove { } }

    async Task<(int Status, string Body)> IPluginHost.GetAsync(string path)
    {
        var r = await _lcu.GetExAsync(path);
        return (r.Status, r.Body);
    }

    Task<bool> IPluginHost.PostAsync(string path, string body) =>
        _lcu.PostAsync(path, body);

    async Task<(bool Ok, int Status, string Body)> IPluginHost.PostExAsync(string path, string body)
    {
        var r = await _lcu.PostExAsync(path, body);
        return (r.Ok, r.Status, r.Body);
    }

    bool IPluginHost.EnsureClient() => _lcu.IsAttached || _lcu.TryAttach();

    /// <summary>
    /// 把插件的窗口摆到主窗口右侧。宿主不接管窗口：插件自己 Show()，
    /// 这里只负责定位 + 主窗移动时带着走。窗口关掉后下一轮重排自动清掉。
    /// </summary>
    void IPluginHost.ShowAuxWindow(IntPtr hwnd, int width, int height)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!_auxWindows.Any(a => a.Hwnd == hwnd))
            _auxWindows.Add((hwnd, width, height));
        RepositionAuxWindows();
    }

    /// <summary>把全部辅助窗口重新摆到主窗口右侧（贴右边、顶端对齐，越界就钳回屏幕内）。</summary>
    private void RepositionAuxWindows()
    {
        if (_auxWindows.Count == 0) return;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        for (int i = _auxWindows.Count - 1; i >= 0; i--)
        {
            var (hwnd, w, h) = _auxWindows[i];
            if (!IsWindow(hwnd)) { _auxWindows.RemoveAt(i); continue; }   // 窗口已关，清掉
            int x = Right + 8;
            int y = Top;
            if (x + w > wa.Right) x = Math.Max(wa.Left, wa.Right - w);     // 右边放不下就贴屏幕右缘
            if (y + h > wa.Bottom) y = Math.Max(wa.Top, wa.Bottom - h);
            SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        }
    }

    /// <summary>
    /// 【仅迁移用】读旧版 config.json 文件里的键（直接解析文件，不经过 Settings 类 ——
    /// v23 起功能参数已迁出全局配置，类里没有这些属性了，但老文件里还有）。
    /// </summary>
    T IPluginHost.GetLegacy<T>(string key, T fallback)
    {
        try
        {
            var path = Path.Combine(AppDirectory, "config.json");
            if (!File.Exists(path)) return fallback;
            using var d = JsonDocument.Parse(File.ReadAllText(path));
            if (d.RootElement.ValueKind == JsonValueKind.Object
                && d.RootElement.TryGetProperty(key, out var v))
            {
                var r = v.Deserialize<T>();
                if (r is not null) return r;
            }
        }
        catch { /* 读不出来就给 fallback */ }
        return fallback;
    }

    /// <summary>
    /// 插件间服务发现：从已加载的插件里按接口找（见契约里的 IVideoSwitcher）。
    /// </summary>
    /// <remarks>
    /// 这里写成 public 而不是显式接口实现，是因为显式实现里的 <c>T?</c> 会被
    /// 编译器当成 <c>Nullable&lt;T&gt;</c>（CS0453）—— 约束虽然从接口继承，
    /// 但它判断「T? 是可空引用还是可空值类型」时不认。写成普通 public 方法就没这个歧义。
    /// </remarks>
    public T? GetService<T>() where T : class => _plugins.FindService<T>();

    private static LogKind MapKind(LogLevel level) => level switch
    {
        LogLevel.Phase => LogKind.Phase,
        LogLevel.Auto => LogKind.Auto,
        LogLevel.Warn => LogKind.Warn,
        LogLevel.Error => LogKind.Error,
        _ => LogKind.Info,
    };

    // ================= 订阅 =================

    /// <summary>
    /// 启动 WebSocket 订阅。订阅是「加速器」不是「唯一数据源」——
    /// 连不上会自动重连，同时 AutoLoop 的慢速轮询始终保留，所以订阅失败不会让程序变瞎。
    /// </summary>
    private void StartWatcher()
    {
        if (_watcher is not null) return;
        if (!_settings.UseWebSocket)
        {
            _subText = "轮询取数（订阅已关）";
            UpdateConn();
            return;
        }

        _watcher = new LcuWatcher(() => _lcu.IsAttached || _lcu.TryAttach() ? _lcu.Credentials : ("", ""));
        _watcher.StateChanged += (on, note) => SafeInvoke(this, () =>
        {
            _subText = on ? "实时订阅" : note;
            UpdateConn();
        });
        _watcher.EventReceived += ev => OnLcuEvent(ev);
        _watcher.Start();
    }

    /// <summary>
    /// 收到推送：阶段变化宿主自己处理（要记日志），其余全部转给插件。
    /// 插件按 uri 订阅，只收到自己关心的那几条。
    /// </summary>
    private void OnLcuEvent(LcuEvent ev)
    {
        if (ev.Uri.Length == 0) return;

        if (ev.Uri.Equals(_settings.PhaseEndpoint, StringComparison.OrdinalIgnoreCase))
        {
            var phase = LcuClient.PlainJsonString(ev.DataJson);
            if (!string.IsNullOrEmpty(phase)) OnPhaseChanged(phase);
        }

        _plugins.FireEvent(new PluginEvent
        {
            Uri = ev.Uri, EventType = ev.EventType, DataJson = ev.DataJson,
        });
    }

    /// <summary>
    /// 阶段变化的唯一入口（订阅和轮询都走这里，所以不会重复记两遍）。
    /// 顺手算出「上一个阶段停留了多少秒」写进日志 —— 卡没卡，看这个数最直接。
    /// 处理完再扇出给全部插件。
    /// </summary>
    private void OnPhaseChanged(string phase)
    {
        if (phase == _lastPhase) return;
        _lastPhase = phase;

        var text = LcuClient.LocalizePhase(phase);
        string note = "";
        if (_phaseEnteredAt != DateTime.MinValue)
            note = "停留 " + FmtDuration(DateTime.Now - _phaseEnteredAt);
        _phaseEnteredAt = DateTime.Now;

        SafeInvoke(this, () => _tip.SetToolTip(_stPhaseBig, "原始阶段名：" + phase));

        Log(LogKind.Phase, phase + (text.Length > 0 ? $"（{text}）" : ""), note);
        _plugins.FirePhase(phase);
    }

    /// <summary>
    /// 低调的次要按钮（设置这类偶尔才点的）。
    /// height 可以压到 24 —— 它现在挤在状态行里，再保持 32 会把那一行撑高，
    /// 但它的可点_HEIGHT 是连着上下留白一起算的，实际并不难按。
    /// </summary>
    private static Button MakeGhostButton(string text, int width, int height = T.ControlH)
    {
        var b = new Button
        {
            Text = text, Width = width, Height = height, Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat, BackColor = T.BgOverlay,
            ForeColor = T.TxSecondary,
            Font = T.Meta(), Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderColor = T.BdStrong;
        return b;
    }

    // ================= 自动化 =================

    private async Task AutoLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await AutoTick(ct);
            }
            catch
            {
                /* 一轮出错不影响下一轮 */
            }
            // 订阅连上之后轮询只作兜底（以及窗口检测，窗口尺寸没有事件可订阅），所以放慢
            int wait = (_watcher?.Connected == true)
                ? Math.Max(1000, _settings.SubscribedPollMs)
                : Math.Max(500, _settings.PollIntervalMs);
            try
            {
                await Task.Delay(wait, ct);
            }
            catch
            {
                return;
            }
        }
    }

    private async Task AutoTick(CancellationToken ct)
    {
        var snap = await _lcu.SampleAsync(ct);
        UpdateStatusPanel(snap);
        LogChangedFields(snap);

        if (!snap.ClientRunning)
        {
            ResetTrackers();
            return;
        }

        // 阶段变化统一走 OnPhaseChanged —— 订阅和轮询共用一个入口，所以不会重复记两遍
        if (!string.IsNullOrEmpty(snap.Phase)) OnPhaseChanged(snap.Phase);

        // 转发给插件：阶段事件之外，每个 tick 都送一份最新快照
        var cs = new ClientSnapshot
        {
            ClientRunning = snap.ClientRunning,
            Phase = snap.Phase,
            PhaseText = snap.PhaseText,
            EogState = snap.EogState,
            WindowRect = snap.WindowRect,
            Diag = snap.Diag,
            TakenAt = snap.TakenAt,
        };
        _lastCs = cs;
        _plugins.FireTick(cs);
    }

    private void ResetTrackers()
    {
        _lastPhase = "";
        _phaseEnteredAt = DateTime.MinValue;
    }

    /// <summary>
    /// 记一行日志（界面列表 + 磁盘各一份）。
    /// Note 放补充信息，界面上右对齐显示，最常见的是「上一阶段停留多久」。
    /// </summary>
    private void Log(LogKind kind, string text, string note = "")
    {
        var entry = new LogEntry { Kind = kind, Text = text, Note = note };
        SafeInvoke(this, () => _log.Push(entry));
        try
        {
            // 行首带日期：以前只有 HH:mm:ss，跨天之后完全看不出某条样本是哪天的，
            // 想复盘"哪天卡住过"根本对不上。加日期是零成本，收益是日志可归档。
            TrimLogFile();
            File.AppendAllText(_logPath,
                $"{entry.Time:MM-dd HH:mm:ss}  [{entry.KindLabel}]  {text}"
                + (string.IsNullOrEmpty(note) ? "" : "   " + note)
                + Environment.NewLine);
        }
        catch { /* 写不进去不影响界面 */ }
    }

    /// <summary>
    /// 只把「真正变化了的字段」记进日志。
    /// 以前是每次都把阶段+结算+窗口整行重写一遍，同一件事被刷成两三条，
    /// 看的人还得自己比对哪列变了。现在一行一个变化，干净得多。
    /// </summary>
    private void LogChangedFields(LcuSnapshot snap)
    {
        string client = snap.ClientRunning ? "已连接" : "未运行";
        if (client != _prevClient)
        {
            Log(snap.ClientRunning ? LogKind.Info : LogKind.Error,
                "客户端 " + client + (snap.ClientRunning ? $"（{_lcu.CredSource}）" : ""));
            _prevClient = client;
        }

        string eog = snap.EogState.Length > 0 ? snap.EogState : "-";
        if (snap.ClientRunning && eog != _prevEog)
        {
            Log(LogKind.Info, "战绩 " + eog);
            _prevEog = eog;
        }

        if (snap.WindowRect.Length > 0 && snap.WindowRect != _prevWindow)
        {
            Log(LogKind.Info, "窗口 " + snap.WindowRect);
            _prevWindow = snap.WindowRect;
        }

        string err = snap.Error ?? "";
        if (err != _prevErr)
        {
            if (err.Length > 0) Log(LogKind.Error, err);
            _prevErr = err;
        }
    }

    // ---------- 自绘标题栏 ----------

    private void TitleBar_Paint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        int w = _titleBar.Width, h = _titleBar.Height;
        float s = DeviceDpi / 96f;

        T.FillRect(g, T.BgBase, new Rectangle(0, 0, w, h));
        // 底部一条细线，把标题栏和状态区分开
        using (var pen = new Pen(T.BdSubtle, Math.Max(1f, s)))
            g.DrawLine(pen, 0, h - 1, w, h - 1);

        using var font = T.Meta();
        var ts = T.MeasureText("LOL 客户端工具箱", font);
        T.DrawText(g, "LOL 客户端工具箱", font,
            new Point((int)(16 * s), (h - ts.Height) / 2), T.TxTertiary);

        // 右上角两个按钮：最小化 / 关闭
        int bw = (int)(46 * s);
        _btnMin = new Rectangle(w - bw * 2, 0, bw, h);
        _btnClose = new Rectangle(w - bw, 0, bw, h);
        if (_minHover) T.FillRect(g, T.BgOverlay, _btnMin);
        if (_closeHover) T.FillRect(g, Color.FromArgb(160, 88, 78), _btnClose);

        using var bf = T.Body();
        T.DrawText(g, "—", bf, CenterIn(_btnMin, T.MeasureText("—", bf)), T.TxSecondary);
        T.DrawText(g, "✕", bf, CenterIn(_btnClose, T.MeasureText("✕", bf)),
                   _closeHover ? Color.White : T.TxSecondary);
    }

    private static Point CenterIn(Rectangle r, Size text) =>
        new(r.X + (r.Width - text.Width) / 2, r.Y + (r.Height - text.Height) / 2);

    private void TitleBar_MouseMove(object? sender, MouseEventArgs e)
    {
        bool mh = _btnMin.Contains(e.Location), ch = _btnClose.Contains(e.Location);
        if (mh != _minHover || ch != _closeHover)
        {
            _minHover = mh; _closeHover = ch;
            _titleBar.Invalidate();
        }
    }

    private void TitleBar_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_btnClose.Contains(e.Location)) Close();
        else if (_btnMin.Contains(e.Location)) WindowState = FormWindowState.Minimized;
        else
        {
            // 按标题栏空白处＝拖动窗口（伪装成系统标题栏的按下）
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
        }
    }

    /// <summary>无边框窗口默认没有投影，借 ClassStyle 拿回来。</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            const int CS_DROPSHADOW = 0x00020000;
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    /// <summary>
    /// 连接行只有一句：状态点 + 「客户端 X · 取数方式」。
    /// 订阅不是独立指标，它只是取数更快的一条路，掉了会自动退回轮询，
    /// 所以不单独占一个位置，也不给它单独的状态色。
    /// </summary>
    private void UpdateConn()
    {
        if (_stConn is null) return;
        bool ok = _clientUp;
        _stConn.Text = ok ? "客户端 已连接" : "客户端 未运行";
        if (ok && _subText.Length > 0) _stConn.Text += " · " + _subText;
        _stConn.ForeColor = ok ? T.TxSecondary : T.TxTertiary;
        _stConnDot.ForeColor = ok ? T.Success : T.TxDisabled;
    }

    private void UpdateStatusPanel(LcuSnapshot snap)
    {
        SafeInvoke(this, () =>
        {
            _clientUp = snap.ClientRunning;
            UpdateConn();

            if (!snap.ClientRunning)
            {
                _stPhaseBig.Text = "未连接";
                _tip.SetToolTip(_stPhaseBig, "");
            }
            else
            {
                var eog = snap.EogState.Length > 0 ? snap.EogState : "";
                // 大字直接显示接口原文（战绩/会话），本地化阶段名挪到悬停提示里 ——
                // 两行都显示"房间中"是重复的，大字给信息、小字给出处的分工更清楚
                _stPhaseBig.Text = eog.Length > 0 ? "战绩 " + eog
                                 : (snap.PhaseText.Length > 0 ? snap.PhaseText
                                 : (snap.Phase.Length > 0 ? snap.Phase : "(空)"));
                _tip.SetToolTip(_stPhaseBig, "原始阶段名：" + snap.Phase);
            }

            _stMinor.Text = $"窗口 {snap.WindowRect} ｜ 已运行 {FmtDuration(DateTime.Now - _appStart)}";

            // 诊断行常驻占位：没内容就是空行，面板高度不再来回跳
            var diag = snap.Diag ?? "";
            bool hasDiag = !string.IsNullOrEmpty(snap.Error) && !string.IsNullOrEmpty(diag);
            _stDiag.Text = hasDiag ? "⚠ " + diag : "";
            _stDiag.ForeColor = hasDiag ? T.Warning : T.TxTertiary;
        });
    }

    private static string FmtDuration(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "<1s";
        if (t.TotalMinutes < 1) return $"{t.TotalSeconds:0}s";
        return $"{(int)t.TotalMinutes}m{t.Seconds:00}s";
    }

    /// <summary>「已运行」用的一套格式：1h05m / 5m03s / 42s。</summary>
    private static string FmtUptime(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h{t.Minutes:00}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m{t.Seconds:00}s";
        return $"{t.Seconds}s";
    }

    // ================= 界面杂项 =================

    private async Task ExportSnapshot()
    {
        var snap = await _lcu.SampleAsync();
        var path = Path.Combine(AppDirectory, $"状态快照_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        var sb = new StringBuilder();
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"lockfile：{_lcu.LockfilePath}");
        sb.AppendLine($"客户端运行：{snap.ClientRunning}");
        sb.AppendLine($"阶段(gameflow-phase)：{snap.Phase}");
        sb.AppendLine($"结算状态：{snap.EogState}");
        sb.AppendLine($"结算接口原始：{snap.EogRaw}");
        sb.AppendLine($"窗口：{snap.WindowRect}");
        if (!string.IsNullOrEmpty(snap.Error)) sb.AppendLine($"错误：{snap.Error}");
        File.WriteAllText(path, sb.ToString());
        SetStatus($"✓ 已导出：{Path.GetFileName(path)}");
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 退出前记一条客户端语言快照（**只读**）。
    ///
    /// 起因：2026-10-25 用户报「关掉工具箱后客户端语言好像掉了（不确定）」。
    /// 全仓库没有任何写客户端 locale 的代码（对客户端的写操作只有「窗口尺寸修正」和
    /// 用户手动点的「热重载客户端」两处，都不碰语言），但光靠读代码证明不了，
    /// 所以退出瞬间把客户端自己报的 region-locale 记一行：
    /// 下次再出现就看这条 —— locale 变了，是我们这边的嫌疑；locale 没变而界面是英文/缺字，
    /// 那就是客户端自己的事，与工具箱无关。有了这条才好判断，不用再靠猜。
    /// 只读 + 500ms 超时，客户端没响应就不记，绝不拖慢退出。
    /// </summary>
    private void LogClientLocaleBeforeExit()
    {
        try
        {
            // 丢到线程池里跑：GetExAsync 内部 await 会回到 UI 上下文，直接在 UI 线程 Wait 会互相等死
            var task = Task.Run(() => _lcu.GetExAsync("/riotclient/region-locale"));
            if (!task.Wait(500))
            {
                Log(LogKind.Info, "退出 · 客户端语言快照", "超时（客户端没响应，可能已经关了）");
                return;
            }

            var (status, body, err) = task.Result;
            var text = body.Trim();
            if (text.Length == 0) text = err;
            if (text.Length > 240) text = text[..240] + "…";
            Log(LogKind.Info, "退出 · 客户端语言快照", $"HTTP {status} {text}");
        }
        catch (Exception ex)
        {
            Log(LogKind.Info, "退出 · 客户端语言快照", "取不到：" + ex.Message);
        }
    }

    private void OpenSettings()
    {
        using var dlg = new SettingsForm(_settings, _plugins.PluginSections(),
            cardCount: _plugins.Cards.Count, knownPlugins: _plugins.KnownPlugins);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _lcu.ClientPathHint = _settings.ClientPathHint;
            _settings.Save(AppDirectory);
            // 插件设置也在同一个对话框里保存，通知插件把卡片状态同步过去
            _plugins.NotifySettingsChanged();
            // 功能启停现在**立即生效**：按新的 DisabledPlugins 对账，该卸的卸、该装的装
            _plugins.SetDisabled(_settings.DisabledPlugins, "设置里调整功能开关");
            ApplyPressStrength();
            ApplyLogRows();           // 日志行数可能改了，重设高度
            RelayoutCards();          // 卡片管理的顺序/显隐可能改了，重新摆放
            UpdatePluginsUi();
            SetStatus("✓ 参数已保存");
        }
    }

    /// <summary>打开插件管理窗（非模态：管理插件时主界面还能看）。</summary>
    private void OpenPluginsManager()
    {
        try
        {
            if (_pluginsForm is { IsDisposed: false })
            {
                _pluginsForm.Activate();
                return;
            }
            _pluginsForm = new PluginsForm(_plugins, _settings, AppDirectory);
            _pluginsForm.FormClosed += (_, _) => _pluginsForm = null;
            _pluginsForm.Show(this);
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, "插件管理窗打开失败", ex.Message);
        }
    }

    /// <summary>
    /// 插件集合变化（加载/卸载/重载）后的界面同步：
    /// 底部计数、卡片区网格、插件管理窗列表。
    /// </summary>
    private void OnPluginsChanged()
    {
        SafeInvoke(this, () =>
        {
            UpdatePluginsUi();
            RelayoutCards();
            ApplyPressStrength();     // 新加载的卡片也要跟当前手感档位一致
            if (_pluginsForm is { IsDisposed: false }) _pluginsForm.RefreshList();
        });
    }

    private void UpdatePluginsUi()
    {
        if (_output is null) return;   // 构造期事件早于控件创建
        int active = _plugins.ActiveCount;
        int total = _plugins.Slots.Count;
        _output.Text = total > active
            ? $"插件：{active} 个已加载（共 {total} 个条目）· 管理"
            : $"插件：{active} 个已加载 · 管理";
    }

    /// <summary>把配置里的力度档下发到所有插件注册的卡片。</summary>
    private void ApplyPressStrength()
    {
        foreach (var a in _plugins.Cards)
            a.Control?.SetPressStrength(_settings.PressStrength);
    }

    /// <summary>
    /// 按设置里的行数重设日志高度（启动、保存设置、窗口大小变化都调）。
    ///
    /// 要卡上限：设置写 6 行、窗口只剩 4 行的高度时，硬撑会让最后一行被状态栏切掉。
    /// 所以「设置的行数」实际是上限，窗口放不下就少显示几行，不会画出边界外。
    /// </summary>
    private void ApplyLogRows()
    {
        int want = Math.Clamp(_settings.LogRows, 1, 20);
        int availPx = (_logHost?.ClientSize.Height ?? want * T.LogRowH) - 26;   // 26 = 标题行
        // 取整到「整行」：不然窗口高度除不尽时会露出半行，看着像被切掉
        int fit = Math.Max(1, availPx / T.LogRowH);
        _log.Height = Math.Min(want, fit) * T.LogRowH;
    }

    /// <summary>
    /// 日志文件限长滚动：超过 5000 行就砍掉最旧的只留尾部。
    /// 不无限涨（没人会去清一个自己不知道会涨的文件），
    /// 也正因为会滚，右下角「导出日志」才是永久留档的正道。
    /// </summary>
    private void TrimLogFile()
    {
        try
        {
            if (!File.Exists(_logPath)) return;
            var lines = File.ReadAllLines(_logPath);
            if (lines.Length <= 5000) return;
            File.WriteAllLines(_logPath, lines.Skip(lines.Length - 5000));
        }
        catch { /* 读不出去就跳过这一次，别影响记日志 */ }
    }

    /// <summary>
    /// 导出采样日志：文件名带时间戳（采样日志_2026-10-17_03-14-02.txt），
    /// 默认定位到桌面。导的是**原样拷贝**，不带任何修改。
    /// </summary>
    private void ExportLog()
    {
        try
        {
            if (!File.Exists(_logPath))
            {
                SetStatus("还没有日志文件可导出", true);
                return;
            }
            using var dlg = new SaveFileDialog
            {
                Title = "导出采样日志",
                FileName = $"采样日志_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt",
                DefaultExt = "txt",
                Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            File.Copy(_logPath, dlg.FileName, overwrite: true);
            SetStatus($"✓ 日志已导出：{dlg.FileName}");
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}", true);
        }
    }

    private void UpdateHint() => _hint.Text = HintText();

    /// <summary>顺带显示当前渲染缩放：如果这里显示 100% 而系统实际是 150%，那界面就是被拉伸糊掉的。</summary>
    private string HintText()
    {
        int percent = (int)Math.Round(DeviceDpi * 100.0 / 96.0);
        return $"需要 .NET 9 桌面运行时 ｜ 当前渲染缩放 {percent}%";
    }

    private void SetStatus(string text, bool warn = false)
    {
        _status.Text = text;
        // 状态不只靠颜色：✓ / ⚠ / ✕ 前缀本身就是一层编码
        _status.ForeColor = warn ? T.Error : text.StartsWith("✓") ? T.Success : TextMain;
    }

    // ---------- 卡片右键：功能说明 / 该功能的设置 ----------

    /// <summary>每张卡片的右键菜单：看这个功能做什么、只打开这个功能的设置。</summary>
    private ContextMenuStrip BuildCardMenu(CardAdapter card)
    {
        var menu = new ContextMenuStrip { Font = T.Body() };
        menu.Items.Add("查看功能说明", null, (_, _) => ShowPluginHelp(card.PluginId, card.PluginName));
        menu.Items.Add("打开此功能设置…", null, (_, _) => OpenSettingsForPlugin(card.PluginId));
        // 顺序靠长按拖动调整，这里不再放「上移/下移」——两套入口只会让人纠结用哪个
        return menu;
    }


    /// <summary>
    /// 本次该用几列：设置里填了就用填的（1–6）；填 0 按卡片数自动算。
    /// 自动规则：≤3 张单列（卡宽一点好读）、4–8 张两列、9 张以上三列。
    /// </summary>
    private int ColumnsFor(int count)
    {
        if (_settings.CardColumns > 0) return Math.Clamp(_settings.CardColumns, 1, 6);
        if (count <= 3) return 1;
        if (count <= 8) return 2;
        return 3;
    }

    /// <summary>
    /// 按当前配置重排卡片区。首次布局、拖动排序、设置窗改显隐，都走这里。
    /// 先摘掉所有卡片控件再按新顺序放回去，所以被关掉的功能自然就消失了。
    /// </summary>
    /// <summary>
    /// 按「网格」摆放卡片。
    ///
    /// 和以前最大的不同：**格子是固定的，卡片可以落在任意格子，空着的格子就空着**。
    /// 这样拖动卡片可以直接丢进空格（「移动到指定网格」），不用滚动去找位置。
    /// 行数优先保证所有卡片放得下，空间富余就多给几格 —— 多出来的就是空格。
    /// </summary>
    private void RelayoutCards()
    {
        if (_cardsHost is null) return;

        int cols = ColumnsFor(_plugins.Cards.Count);
        int pad = T.PadOuter;
        int cellH = T.CardH + CardGap;
        int innerW = Math.Max(320, _cardsHost.ClientSize.Width - pad * 2);
        int cardW = (innerW - CardGap * (cols - 1)) / cols;

        // 行数（自动）＝ 放下所有卡片所需行数，**如果最后一行正好铺满，就再补一行空格**。
        // 例：3 列时 6 张 = 2 行铺满 → 用 3 行（多出的 3 格是留白，也是拖动落点）；
        //     7 张 = 3 行、最后一行本来就有空位 → 仍用 3 行，不再额外补。
        // 只看卡片数决定，跟窗口高度无关 —— 所以窗口拉大拉小，留白始终是「最多一行」。
        int count = _plugins.Cards.Count;
        int needRows = Math.Max(1, (count + cols - 1) / cols);
        int autoRows = needRows + (count > 0 && count % cols == 0 ? 1 : 0);
        int rows = _settings.CardRows > 0
            ? Math.Max(needRows, Math.Clamp(_settings.CardRows, 1, 10))
            : autoRows;

        // 卡片区高度按网格算：上留白 + 行数 × 卡高 + 行距 + 下留白。
        // 不撑满窗口 —— 那样卡片下面的富余空间会变成一大片背景色。
        _cardsHost.Height = T.Sp3 + rows * cellH - CardGap + T.Sp3;

        int cells = rows * cols;
        _grid = BuildGrid(cells);
        _gridCols = cols;
        _gridCardW = cardW;
        _gridCells = cells;

        _cardsHost.SuspendLayout();
        try
        {
            foreach (var a in _plugins.Cards)
                if (a.Control.Parent == _cardsHost) _cardsHost.Controls.Remove(a.Control);
            foreach (var leftover in _cardsHost.Controls.OfType<Label>().ToList())
                _cardsHost.Controls.Remove(leftover);

            for (int i = 0; i < cells; i++)
            {
                var a = _grid[i];
                if (a is null) continue;      // 空格子：什么都不放，等着被拖进来
                var c = a.Control;
                c.Dock = DockStyle.None;
                c.Margin = new Padding(0);
                c.Size = new Size(cardW, T.CardH);
                c.Location = new Point(pad + (i % cols) * (cardW + CardGap),
                                       T.Sp3 + (i / cols) * cellH);
                c.ContextMenuStrip = BuildCardMenu(a);

                // 长按拖动：先解绑再绑，避免每次重排累积一堆处理器
                a.DragStarted -= CardDragStarted;
                a.DragStarted += CardDragStarted;
                a.DragMoved -= CardDragMoved;
                a.DragMoved += CardDragMoved;
                a.DragDropped -= CardDragDropped;
                a.DragDropped += CardDragDropped;

                _cardsHost.Controls.Add(c);
            }

            if (_plugins.Cards.Count == 0)
            {
                _cardsHost.Controls.Add(new Label
                {
                    Text = "所有功能都关掉了 —— 点底部「插件」或设置里的功能列表重新打开（不用重启）",
                    AutoSize = false,
                    Location = new Point(pad, T.Sp3),
                    Size = new Size(innerW, 24),
                    ForeColor = TextDim,
                    Font = T.Meta(),
                });
            }
        }
        finally
        {
            _cardsHost.ResumeLayout();
        }

        _cardsHost.Invalidate();   // 空格的落点框由容器自己画
    }

    /// <summary>
    /// 把 CardOrder 摊开成长度为 cells 的格子数组（元素 null = 空格）。
    /// 规则：按 CardOrder 的格子索引就位 → 跳过空格/已卸载的插件/重复 id →
    /// 剩下没放进去的（新装的）按 order 找第一个空格塞进去。
    /// </summary>
    private List<CardAdapter?> BuildGrid(int cells)
    {
        var byId = new Dictionary<string, CardAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _plugins.Cards) byId[c.PluginId] = c;

        var grid = new List<CardAdapter?>(new CardAdapter?[cells]);
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < cells && i < _settings.CardOrder.Count; i++)
        {
            var id = _settings.CardOrder[i];
            if (string.IsNullOrEmpty(id)) continue;                // 空格
            if (!byId.TryGetValue(id, out var card)) continue;     // 插件没装 / 被关掉
            if (!placed.Add(id)) continue;                         // 同一个 id 出现两次
            grid[i] = card;
        }

        foreach (var c in _plugins.Cards.OrderBy(x => x.Order))
        {
            if (placed.Contains(c.PluginId)) continue;
            int free = grid.FindIndex(x => x is null);
            if (free < 0) break;                                   // 没格子了（卡片比格子多）
            grid[free] = c;
            placed.Add(c.PluginId);
        }
        return grid;
    }

    /// <summary>屏幕坐标 → 格子序号；不在网格范围内返回 -1。</summary>
    private int CellAtScreen(Point screenPt)
    {
        if (_cardsHost is null || _gridCols <= 0 || _gridCardW <= 0) return -1;

        var local = _cardsHost.PointToClient(screenPt);
        int relX = local.X - T.PadOuter;
        int relY = local.Y - T.Sp3;
        if (relX < 0 || relY < 0) return -1;

        int col = relX / (_gridCardW + CardGap);
        int row = relY / (T.CardH + CardGap);
        if (col < 0 || col >= _gridCols) return -1;

        int idx = row * _gridCols + col;
        return idx < _gridCells ? idx : -1;
    }

    /// <summary>第 i 格在容器里的矩形（画空格落点框用）。</summary>
    private Rectangle CellRect(int i) =>
        new(T.PadOuter + (i % _gridCols) * (_gridCardW + CardGap),
            T.Sp3 + (i / _gridCols) * (T.CardH + CardGap),
            _gridCardW, T.CardH);

    // ---------- 长按拖动：把卡片放到某个格子里 ----------

    private void CardDragStarted(object? sender, EventArgs e)
    {
        _dragSrc = sender as CardAdapter;
        if (_dragSrc is null) return;
        _dropCell = -1;
        _cardsHost?.Invalidate();      // 网格线只在拖动时出现，所以一开始就得重画
        SetStatus("拖到目标格子松手 —— 空格子也能放");
    }

    /// <summary>
    /// 拖动中：算出鼠标悬在哪一格，标出来。
    /// 那一格有卡片 → 让卡片描边；那一格是空的 → 由容器画一个虚线框（卡片画不出自己不存在的地方）。
    /// </summary>
    private void CardDragMoved(object? sender, Point screenPt)
    {
        if (_dragSrc is null) return;

        int cell = CellAtScreen(screenPt);
        if (cell == _dropCell) return;      // 没换格子就别重绘
        _dropCell = cell;

        var occupied = cell >= 0 && cell < _grid.Count ? _grid[cell] : null;
        foreach (var a in _plugins.Cards)
            a.Control?.SetDropHint(!ReferenceEquals(a, _dragSrc) && ReferenceEquals(a, occupied));

        _cardsHost?.Invalidate();
    }

    /// <summary>松手：落到那一格。目标格有卡就换位，空格就直接搬过去。</summary>
    private void CardDragDropped(object? sender, EventArgs e)
    {
        var src = _dragSrc;
        int cell = _dropCell;
        _dragSrc = null;
        _dropCell = -1;

        foreach (var a in _plugins.Cards) a.Control?.SetDropHint(false);
        _cardsHost?.Invalidate();

        if (src is null) return;
        if (cell < 0) { SetStatus("松手位置不在格子上，位置未变"); return; }

        MoveCardToCell(src.PluginId, cell);
    }

    /// <summary>
    /// 把卡片挪到第 cell 格。
    /// 目标格有卡 → 跟它换（直接覆盖会把那张卡弄丢）；
    /// 目标格是空的 → 卡片搬过去，原格留空（这才是「移动到指定格子」）。
    /// </summary>
    private void MoveCardToCell(string srcId, int cell)
    {
        if (cell < 0 || cell >= _grid.Count) return;

        var ids = _grid.Select(c => c?.PluginId ?? "").ToList();   // "" = 空格
        int from = ids.IndexOf(srcId);
        if (from < 0 || from == cell) return;

        string displaced = ids[cell];
        ids[cell] = srcId;
        ids[from] = displaced;      // 空格就搬走，有卡就换位

        _settings.CardOrder = ids;
        _settings.Save(AppDirectory);
        RelayoutCards();
        SetStatus("✓ 位置已保存");
    }
    /// <summary>
    /// 显示插件的说明文件。约定放在 plugins/&lt;id&gt;/说明.md，
    /// 找不到就显示一段提示，不弹错误框（缺说明是内容问题，不是故障）。
    /// </summary>
    private void ShowPluginHelp(string pluginId, string pluginName)
    {
        string text = "";
        try
        {
            var folder = _plugins.PluginFolder(pluginId);
            if (folder is not null)
            {
                foreach (var name in new[] { "说明.md", "README.md" })
                {
                    var p = Path.Combine(folder, name);
                    if (File.Exists(p)) { text = File.ReadAllText(p); break; }
                }
            }
        }
        catch (Exception ex) { text = "读取说明失败：" + ex.Message; }

        if (text.Trim().Length == 0)
            text = $"{pluginName}\n\n这个功能还没有写说明文件。\n\n按约定应放在：plugins/{pluginId}/说明.md";

        using var dlg = new HelpForm($"{pluginName} · 功能说明", text);
        dlg.ShowDialog(this);
    }

    private void OpenSettingsForPlugin(string pluginId)
    {
        try
        {
            using var dlg = new SettingsForm(_settings, _plugins.PluginSections(), pluginId,
                _plugins.Cards.Count, _plugins.KnownPlugins);
            dlg.ShowDialog(this);
            ApplyPressStrength();
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, "打开设置失败", ex.Message);
        }
    }

    private static void SafeInvoke(Control c, Action a)
    {
        try
        {
            if (c.IsDisposed) return;
            if (c.InvokeRequired) c.BeginInvoke(a);
            else a();
        }
        catch
        {
            /* 关闭窗口时不抛异常 */
        }
    }

    // ================= 热插拔自动化验收（--hotplug-test） =================

    private sealed class HotPlugStep
    {
        public string Name = "";
        public bool Pass;
        public long Ms;
        public string Detail = "";
    }

    /// <summary>
    /// 端到端验收：不重启进程，依次验证「新增 → 覆盖 → 停用/启用 → 坏包回退 → 删除」。
    ///
    /// 前置（由外部脚本准备）：
    ///   · 环境变量 LCT_PLUGINS_DIR 指向一个**空的临时插件目录**（绝不能用真实 plugins 目录）；
    ///   · 环境变量 LCT_HOTPLUG_FIXTURE 指向夹具根，里面有 v1/ 和 v2/ 两个可复制目录。
    ///
    /// 结果写成 Markdown 报告（参数给的路径），退出码 0=全过，1=有失败。
    /// 整个过程窗口在屏幕外，不打扰用户。
    /// </summary>
    private async void RunHotPlugTest()
    {
        var steps = new List<HotPlugStep>();
        var reportPath = _hotplugReport!;
        var fixture = Environment.GetEnvironmentVariable("LCT_HOTPLUG_FIXTURE")
                      ?? Path.Combine(AppDirectory, "selftest", "hotplug");
        const string id = "hotplugfixture";
        var pluginDir = Path.Combine(PluginsRoot, id);

        void Add(string name, bool pass, long ms, string detail = "")
        {
            steps.Add(new HotPlugStep { Name = name, Pass = pass, Ms = ms, Detail = detail });
            Log(pass ? LogKind.Info : LogKind.Error, "自测·热插拔", $"{name} → {(pass ? "PASS" : "FAIL")}（{ms} ms）{detail}");
        }

        async Task<(bool Ok, long Ms)> UntilAsync(Func<bool> cond, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (cond()) return (true, sw.ElapsedMilliseconds);
                await Task.Delay(100);
            }
            return (cond(), sw.ElapsedMilliseconds);
        }

        PluginSlot? Slot() => _plugins.Slots.FirstOrDefault(s => s.Id == id);
        bool CardHas(string rev) =>
            _plugins.Cards.Any(c => c.PluginId == id && c.Title.Contains(rev, StringComparison.Ordinal));

        try
        {
            // 安全闸：绝不在真实插件目录上跑（会把用户的插件全删掉）
            var realPlugins = Path.Combine(AppDirectory, "plugins");
            if (string.Equals(Path.GetFullPath(PluginsRoot), Path.GetFullPath(realPlugins),
                    StringComparison.OrdinalIgnoreCase))
            {
                Add("安全闸", false, 0, "LCT_PLUGINS_DIR 指向了真实 plugins 目录，拒绝执行");
            }
            else if (!Directory.Exists(Path.Combine(fixture, "v1")) || !Directory.Exists(Path.Combine(fixture, "v2")))
            {
                Add("夹具存在", false, 0, $"找不到夹具：{fixture}（先跑 tools/hotplug-fixtures.ps1）");
            }
            else
            {
                // 干净起点
                try { if (Directory.Exists(pluginDir)) Directory.Delete(pluginDir, true); } catch { }
                _plugins.Reconcile("自测：清空");
                var (ok0, ms0) = await UntilAsync(() => _plugins.Cards.Count == 0 && _plugins.ActiveCount == 0, 5000);
                Add("T0 初始为空", ok0, ms0, $"卡片 {_plugins.Cards.Count} / 运行 {_plugins.ActiveCount}");

                // T1 运行中新增
                CopyDirectory(Path.Combine(fixture, "v1"), pluginDir);
                var (ok1, ms1) = await UntilAsync(
                    () => Slot() is { State: PluginState.Active } && CardHas("HOTPLUG-V1"), 20000);
                int gen1 = Slot()?.Generation ?? 0;
                Add("T1 运行中新增插件", ok1, ms1, $"代际 {gen1}，卡片「{CardsOf(id)}」");

                // T2 覆盖 dll 自动重载
                CopyDirectory(Path.Combine(fixture, "v2"), pluginDir);
                var (ok2, ms2) = await UntilAsync(
                    () => (Slot()?.Generation ?? 0) > gen1 && CardHas("HOTPLUG-V2")
                          && _plugins.Cards.Count(c => c.PluginId == id) == 1, 25000);
                Add("T2 覆盖后自动换新版本", ok2, ms2,
                    $"代际 {Slot()?.Generation}，卡片「{CardsOf(id)}」（应只有一张）");

                // T3 停用（立即卸载）
                _plugins.SetDisabled(new[] { id }, "自测：停用");
                var (ok3, ms3) = await UntilAsync(
                    () => !_plugins.Cards.Any(c => c.PluginId == id)
                          && _plugins.Slots.All(s => s.Id != id || s.State == PluginState.Disabled), 10000);
                Add("T3 停用立即生效", ok3, ms3, $"状态 {PluginStateText.Of(Slot()?.State ?? PluginState.Discovered)}");

                // T4 启用（立即装回）
                _plugins.SetDisabled(Array.Empty<string>(), "自测：启用");
                var (ok4, ms4) = await UntilAsync(() => CardHas("HOTPLUG-V2"), 20000);
                Add("T4 启用立即生效", ok4, ms4, $"卡片「{CardsOf(id)}」");

                // T5 目录改名往返：旧目录消失要卸载，改名回来后要重新加载
                // （FileSystemWatcher 对目录改名只发一条 Renamed 事件，不能只认 dll 扩展名）
                var renamed = pluginDir + "-renamed";
                bool ok5 = false;
                string renameNote = "";
                try
                {
                    try { if (Directory.Exists(renamed)) Directory.Delete(renamed, true); } catch { }
                    Directory.Move(pluginDir, renamed);
                    var (gone, msGone) = await UntilAsync(
                        () => !_plugins.Cards.Any(c => c.PluginId == id)
                              && _plugins.Slots.All(s => s.Id != id || s.State != PluginState.Active), 15000);
                    Directory.Move(renamed, pluginDir);
                    var (back, msBack) = await UntilAsync(() => CardHas("HOTPLUG-V2"), 20000);
                    ok5 = gone && back;
                    renameNote = $"卸载 {msGone} ms / 改回 {msBack} ms";
                }
                catch (Exception ex) { renameNote = ex.Message; }
                Add("T5 目录改名往返", ok5, 0, renameNote);

                // T5b 清单半写入（P1 回归）：运行中改 plugin.json（编辑器自动保存 / 先写清单后写 dll）
                // 绝不能让正在跑的插件被当成「目录已移除」卸载掉。
                int genBeforeBadMf = Slot()?.Generation ?? 0;
                var mfPath = Path.Combine(pluginDir, "plugin.json");
                try
                {
                    File.WriteAllText(mfPath, "{ \"id\": \"hotplugfixture\", \"name\": ");
                    await Task.Delay(2500);
                }
                catch { }
                bool ok5b = Slot() is { State: PluginState.Active } s5b
                            && s5b.Generation == genBeforeBadMf && CardHas("HOTPLUG-V2");
                Add("T5b 清单半写入不卸载旧版", ok5b, 2500,
                    $"代际 {Slot()?.Generation}（应仍为 {genBeforeBadMf}），卡片「{CardsOf(id)}」");

                // T5c 清单恢复：应照常运行，不该被反复重载
                try
                {
                    File.Copy(Path.Combine(fixture, "v2", "plugin.json"), mfPath, overwrite: true);
                    await Task.Delay(1500);
                }
                catch { }
                bool ok5c = Slot() is { State: PluginState.Active } s5c
                            && s5c.Generation == genBeforeBadMf && CardHas("HOTPLUG-V2");
                Add("T5c 清单恢复后照常运行", ok5c, 1500,
                    $"代际 {Slot()?.Generation}（应仍为 {genBeforeBadMf}）");

                // T6 坏 dll：影子校验应保留旧版本
                int genBeforeBad = Slot()?.Generation ?? 0;
                var dll = Path.Combine(pluginDir, "HotPlugFixture.dll");
                try
                {
                    File.WriteAllBytes(dll, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 });
                    await Task.Delay(5000);
                }
                catch { }
                bool ok6 = Slot() is { State: PluginState.Active } s6
                           && s6.Generation == genBeforeBad && CardHas("HOTPLUG-V2");
                Add("T6 坏包不顶掉旧版本", ok6, 5000,
                    $"代际 {Slot()?.Generation}（应仍为 {genBeforeBad}），卡片「{CardsOf(id)}」");

                // T7 删除目录 → 卸载 + 程序集回收
                try { Directory.Delete(pluginDir, true); } catch { }
                var (ok7a, ms7a) = await UntilAsync(
                    () => !_plugins.Cards.Any(c => c.PluginId == id)
                          && _plugins.Slots.All(s => s.Id != id || s.State is not PluginState.Active), 15000);
                await Task.Delay(4000);   // 给卸载校验的 GC 循环留时间
                bool zombie = _plugins.Slots.Any(s => s.Id == id && s.State == PluginState.Zombie);
                Add("T7 删除后卸载并回收", ok7a && !zombie, ms7a,
                    zombie ? "程序集未被回收（僵尸）" : "无僵尸");
            }
        }
        catch (Exception ex)
        {
            Add("未捕获异常", false, 0, ex.Message);
        }
        finally
        {
            // ---- 写报告 ----
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# 热插拔自动化验收报告");
                sb.AppendLine();
                sb.AppendLine($"- 时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"- 宿主目录：`{AppDirectory}`");
                sb.AppendLine($"- 插件目录：`{PluginsRoot}`");
                sb.AppendLine($"- 夹具目录：`{fixture}`");
                sb.AppendLine();
                sb.AppendLine("| 步骤 | 结果 | 耗时 | 说明 |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var s in steps)
                    sb.AppendLine($"| {Esc(s.Name)} | {(s.Pass ? "PASS" : "**FAIL**")} | {s.Ms} ms | {Esc(s.Detail)} |");
                sb.AppendLine();
                bool all = steps.Count > 0 && steps.All(s => s.Pass);
                sb.AppendLine($"## 结论：{(all ? "PASS（全部通过）" : "FAIL")}");
                sb.AppendLine();
                sb.AppendLine("### 结束时插件快照");
                sb.AppendLine();
                sb.AppendLine("```");
                foreach (var s in _plugins.Slots)
                    sb.AppendLine($"{s.Id,-20} {PluginStateText.Of(s.State),-12} gen={s.Generation,-3} {s.LastError}");
                sb.AppendLine("```");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
                File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
                Log(LogKind.Info, "自测·热插拔", $"报告已写入 {reportPath}");
                Environment.ExitCode = all ? 0 : 1;
            }
            catch (Exception ex)
            {
                Log(LogKind.Error, "自测·热插拔", "报告写入失败：" + ex.Message);
                Environment.ExitCode = 1;
            }

            BeginInvoke(new Action(Close));
        }

        static string Esc(string s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

        string CardsOf(string pid) =>
            string.Join(" / ", _plugins.Cards.Where(c => c.PluginId == pid).Select(c => c.Title));
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    // ================= 真实插件卸载审计（--plugin-audit） =================

    /// <summary>
    /// 对当前插件目录里每个运行中的插件做一次「重载」，然后看旧代际的程序集有没有被回收。
    /// 这是验证现有插件是否满足热插拔规范（Stop 收尾干净）的手段：
    /// 有后台线程/窗口/静态引用没处理好，就会在报告里标红。
    /// </summary>
    private async void RunPluginAudit()
    {
        // 每一行同时带「这条算不算失败」——不能靠事后搜字符串判红，
        // 否则「重载失败/未卸载」会被漏掉（2026-11-25 子 agent 验收发现的假 PASS）。
        var rows = new List<(string Line, bool Ok)>();
        var other = new List<string>();
        var targets = _plugins.Slots
            .Where(s => s.State == PluginState.Active)
            .OrderBy(s => s.Manifest.Order)
            .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var s in targets)
        {
            string id = s.Id, name = s.Name;
            int gen = s.Generation;
            bool ok = false;
            string note = "";
            int stopMs = 0, totalMs = 0;
            try
            {
                ok = _plugins.Reload(id, "自检审计");
                // 等这一代的回收审计出现（最多 6s），而不是盲等固定时长：
                // 原来固定 4s，真僵尸时可能还没跑完就判「未卸载」。
                var swWait = Stopwatch.StartNew();
                while (swWait.ElapsedMilliseconds < 6000
                       && !_plugins.UnloadAudits.Any(a => a.Id == id && a.Generation == gen))
                    await Task.Delay(100);
            }
            catch (Exception ex) { note = ex.Message.Replace("|", "/"); }

            var audit = _plugins.UnloadAudits.FirstOrDefault(a => a.Id == id && a.Generation == gen);
            if (audit is not null) { stopMs = audit.StopMs; totalMs = audit.TotalMs; }
            // Stop 超规范只提醒、不算失败：慢一点用户还能感知，卡死（僵尸）才是硬失败。
            if (audit is not null && totalMs > 500)
                note = (note.Length > 0 ? note + "；" : "") + $"Stop 收尾 {totalMs} ms 超过规范 500ms";
            string collected = audit is null ? "未卸载" : audit.Collected ? "是" : "**否（僵尸）**";
            var now = _plugins.Slots.FirstOrDefault(x => x.Id == id);
            bool rowOk = ok && audit is not null && audit.Collected;
            rows.Add(($"| {id} | {name} | {gen} → {now?.Generation ?? 0} | {PluginStateText.Of(now?.State ?? PluginState.Failed)} | {(ok ? "是" : "否")} | {stopMs} / {totalMs} ms | {collected} | {note} |", rowOk));
        }

        foreach (var s in _plugins.Slots.Where(s => s.State is not PluginState.Active))
            other.Add($"- `{s.Id}` · {PluginStateText.Of(s.State)} · {s.LastError}");

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 插件重载 / 卸载审计报告");
            sb.AppendLine();
            sb.AppendLine($"- 时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- 插件目录：`{PluginsRoot}`");
            sb.AppendLine();
            sb.AppendLine("| 插件 | 名称 | 代际 | 重载后状态 | 重载成功 | Stop/收尾耗时 | 旧代已回收 | 备注 |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var r in rows) sb.AppendLine(r.Line);
            if (rows.Count == 0) sb.AppendLine("| （无运行中插件） | | | | | | | |");
            sb.AppendLine();
            if (other.Count > 0)
            {
                sb.AppendLine("## 非运行中条目");
                sb.AppendLine();
                foreach (var o in other) sb.AppendLine(o);
                sb.AppendLine();
            }
            bool failedRows = rows.Any(r => !r.Ok);
            bool failedEntries = _plugins.Slots.Any(s => s.State == PluginState.Failed);
            bool bad = failedRows || failedEntries;
            string why = failedRows
                ? "存在重载失败 / 未卸载 / 旧代际未回收（见上表）"
                : failedEntries
                    ? "存在加载失败的插件条目（见「非运行中条目」）"
                    : "全部重载成功，旧代际均已回收";
            sb.AppendLine($"## 结论：{why}");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_pluginAudit!))!);
            File.WriteAllText(_pluginAudit!, sb.ToString(), new UTF8Encoding(false));
            Log(LogKind.Info, "自测·审计", $"报告已写入 {_pluginAudit}");
            Environment.ExitCode = bad ? 1 : 0;
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, "自测·审计", "报告写入失败：" + ex.Message);
            Environment.ExitCode = 1;
        }

        BeginInvoke(new Action(Close));
    }

    /// <summary>自测用：把（屏幕外的）窗口自渲染存盘。</summary>
    private static void ShootForm(Form f, string path)
    {
        using var bmp = new Bitmap(f.Width, f.Height);
        f.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>自测用：递归找设置窗里那个「开发者选项」折叠按钮。</summary>
    private static Button? FindDevButton(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is Button b && c.Text.Contains("开发者选项")) return b;
            var hit = FindDevButton(c);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 自测用：把设置窗里每个 TableLayoutPanel 的每一行（标签 + 控件类型 + 当前值）
    /// 导进日志。插件设置的 schema 通用渲染是否正确，看这个清单就行 ——
    /// 比肉眼核对截图可靠，也不会漏（DrawToBitmap 截不全滚动区）。
    /// </summary>
    private void DumpSettingsForm(Form dlg)
    {
        foreach (var tbl in AllControls(dlg).OfType<TableLayoutPanel>())
        {
            for (int r = 0; r < tbl.RowCount; r++)
            {
                var label = tbl.GetControlFromPosition(0, r) as Label;
                var input = tbl.GetControlFromPosition(1, r);
                if (label is null && input is null) continue;
                string val = input switch
                {
                    CheckBox cb => cb.Checked ? "✓开" : "✗关",
                    NumericUpDown n => n.Value.ToString(),
                    TextBox t => $"\"{t.Text}\"",
                    ComboBox c => c.SelectedItem?.ToString() ?? "(空)",
                    TrackBar tb => tb.Value + "%",
                    null => "(无控件)",
                    _ => input.GetType().Name,
                };
                Log(LogKind.Info, "自测·设置行", $"[{label?.Text ?? "?"}] {input?.GetType().Name ?? "—"} = {val}");
            }
        }
    }

    private static IEnumerable<Control> AllControls(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var sub in AllControls(c))
                yield return sub;
        }
    }
}

/// <summary>
/// 参数设置对话框。
///
/// 两类内容：① 宿主全局项（采样/接口路径/客户端位置/手感）—— 硬编码的几个分区；
/// ② 插件设置 —— 按各插件 plugin.json 里的 schema 由 <see cref="MakeInput"/> 通用渲染，
/// 插件自己一行 UI 代码都不用写。默认可见区放 show=always 的项，
/// 开发者选项里放全局排障项 + show=dev 的插件项。
/// </summary>
/// <summary>
/// 功能说明查看窗：深色、只读、可拖动缩放、Ctrl+A 全选复制。
/// 内容来自 plugins/&lt;id&gt;/说明.md —— 功能多了以后「这是干啥的」得能在程序里查到。
/// </summary>
internal sealed class HelpForm : Form
{
    public HelpForm(string title, string text)
    {
        T.DarkTitle(this);
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        ClientSize = new Size(720, 620);
        MinimumSize = new Size(460, 320);
        BackColor = T.BgBase;
        ForeColor = T.TxPrimary;
        Font = T.Body();

        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            BackColor = T.BgSunken,
            ForeColor = T.TxPrimary,
            Font = new Font("Microsoft YaHei UI", 10f),
            Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"),
        };

        var bottom = new Panel
        {
            Dock = DockStyle.Bottom, Height = 52, BackColor = T.BgBase,
            Padding = new Padding(T.PadOuter, 10, T.PadOuter, 8),
        };
        var close = new Button
        {
            Text = "关闭", Width = 90, Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat, BackColor = T.BgRaised, ForeColor = T.TxPrimary,
            Height = T.ControlH,
        };
        close.FlatAppearance.BorderColor = T.TxTertiary;
        close.Click += (_, _) => Close();
        bottom.Controls.Add(close);

        Controls.Add(box);
        Controls.Add(bottom);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }
}

internal sealed class SettingsForm : Form
{
    /// <summary>标题栏暗色必须在句柄创建后设置一次（构造函数里还没有句柄）。</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        T.DarkTitle(this);
    }

    private readonly Settings _s;
    private readonly List<PluginSettingsSection> _sections;
    /// <summary>当前卡片数。用来算「自动」到底是几列几行 —— 设置窗里要把它显示出来。</summary>
    private readonly int _cardCount;
    /// <summary>插件设置控件与存储的绑定，点保存时统一写回。</summary>
    private readonly List<(Control Input, IPluginSettings Store, SettingSchema Schema)> _bind = new();
    private Action? _toggleDev;   // 由构造函数末尾赋值，供快捷键调用

    // 功能管理的「草稿」：点保存才写回 _s，点取消就当没改过
    private HashSet<string> _draftDisabled = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>功能清单（含已停用/加载失败的插件）—— 否则全关掉后再也找不到打开的入口。</summary>
    private readonly List<(string Id, string Name)> _known;
    private readonly bool _showFunctions;

    public SettingsForm(Settings s, List<PluginSettingsSection> sections, string? onlyPluginId = null,
                        int cardCount = 0, List<(string Id, string Name)>? knownPlugins = null)
    {
        _s = s;
        _cardCount = cardCount;
        // 右键某张卡片进来的：只渲染这个插件的分区，别的都不显示
        _sections = string.IsNullOrEmpty(onlyPluginId)
            ? sections
            : sections.Where(x => x.PluginId == onlyPluginId).ToList();
        _known = knownPlugins ?? sections.Select(x => (x.PluginId, x.PluginName)).ToList();
        _showFunctions = string.IsNullOrEmpty(onlyPluginId) && _known.Count > 0;
        var scopeName = _sections.FirstOrDefault()?.PluginName;
        T.DarkTitle(this);   // HandleCreated 之前调用也生效（DWM 会在句柄创建时应用）
        Text = string.IsNullOrEmpty(onlyPluginId) ? "参数设置" : $"{scopeName} · 参数设置";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ClientSize = new Size(640, 760);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = T.BgBase;
        Font = T.Body();
        ForeColor = T.TxPrimary;

        var root = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(T.PadOuter, 12, T.PadOuter, 8) };

        var tbl = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true,
            BackColor = T.BgBase,
        };
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));

        void Section(string text) => SectionIn(tbl, text);
        void Row(string label, Control input, string tip = "") => RowIn(tbl, label, input, tip);

        // 跨两列、按内容自动撑高的整块（卡片管理这种自定义列表用它）
        void AutoBlock(TableLayoutPanel host, Control c)
        {
            c.Dock = DockStyle.Top;
            host.Controls.Add(c, 0, host.RowCount - 0);
            host.SetColumnSpan(c, 2);
            host.RowCount++;
            host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        // ---- 功能管理（启用 / 关闭）----
        // 管的是「功能」不是「卡片」：纯服务插件（如 watchvideo）也列在这里 ——
        // 它虽然不画卡片，但关掉它，「看视频（自动）」就切不了窗口了。
        // 卡片排布是另一回事：在主界面上长按卡片拖动。
        // 只在完整设置窗里出现；右键某个插件进设置时不显示（那样改不全）。
        if (_showFunctions)
        {
            Section("功能 · 启用 / 关闭");

            _draftDisabled = new HashSet<string>(_s.DisabledPlugins, StringComparer.OrdinalIgnoreCase);

            var listBox = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = T.BgBase,
                Margin = new Padding(0),
            };

            void RebuildList()
            {
                listBox.SuspendLayout();
                try
                {
                    listBox.Controls.Clear();
                    foreach (var (pluginId, pluginName) in OrderedKnownPlugins())
                    {
                        var row = new FlowLayoutPanel
                        {
                            FlowDirection = FlowDirection.LeftToRight,
                            WrapContents = false,
                            AutoSize = true,
                            Height = 30,
                            Margin = new Padding(0, 0, 0, 4),
                            BackColor = T.BgBase,
                        };
                        var on = new CheckBox
                        {
                            Text = pluginName,
                            Checked = !_draftDisabled.Contains(pluginId),
                            Width = 320, Height = 28,
                            ForeColor = T.TxPrimary, Font = T.Body(),
                            Tag = pluginId,
                        };
                        on.CheckedChanged += (_, _) =>
                        {
                            if (on.Checked) _draftDisabled.Remove(pluginId);
                            else _draftDisabled.Add(pluginId);
                        };
                        row.Controls.Add(on);
                        listBox.Controls.Add(row);
                    }
                }
                finally
                {
                    listBox.ResumeLayout();
                }
            }

            RebuildList();
            AutoBlock(tbl, listBox);

            AutoBlock(tbl, new Label
            {
                Text = "关掉的功能立即卸载（不占资源、不起线程），重新勾选立即加载 —— 保存后马上生效，不用重启。\n卡片顺序不在这里调 —— 在主界面上长按卡片拖动。",
                AutoSize = false, Height = 52, Dock = DockStyle.Top,
                ForeColor = T.TxTertiary, Font = T.Meta(),
                Margin = new Padding(0, 2, 0, T.Sp2),
            });
        }

        // ---- 布局（卡片网格 + 日志行数）----
        NumericUpDown? numCols = null;
        NumericUpDown? numRows = null;
        NumericUpDown? numLog = null;
        if (string.IsNullOrEmpty(onlyPluginId))
        {
            Section("卡片区布局");

            // 「填 0 就是自动」这种约定太隐晦，改成胶囊开关（跟卡片右边的自动开关同一个造型）。
            // 开着 = 自动，数字框灰掉；关掉 = 手动，数字框可改。
            // 状态文字跟着实时变，省得用户按完还要回主界面数格子才知道结果。
            (Action Sync, Control Box) AutoRow(NumericUpDown num, Func<int> autoValue, string unit,
                                               Action? onChanged = null)
            {
                var box = new FlowLayoutPanel
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = new Padding(0),
                    BackColor = T.BgBase,
                };

                var toggle = new CapsuleToggle
                {
                    Checked = num.Value == 0,
                    Margin = new Padding(0, (T.ControlH - 24) / 2, 10, 0),
                };

                num.Width = 56;
                num.Height = T.ControlH;
                num.TextAlign = HorizontalAlignment.Center;
                num.BackColor = T.BgSunken;      // 不设就是系统白，跟暗色主题不是一家人
                num.ForeColor = T.TxPrimary;

                var state = new Label
                {
                    AutoSize = false, Width = 104, Height = T.ControlH,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Font = T.Meta(),
                    Margin = new Padding(8, 0, 0, 0),
                };

                bool syncing = false;
                void Sync()
                {
                    if (syncing) return;
                    syncing = true;
                    try
                    {
                        bool auto = toggle.Checked;
                        if (auto && num.Value != 0) num.Value = 0;
                        if (!auto && num.Value == 0)
                            num.Value = Math.Clamp(autoValue(), num.Minimum, num.Maximum);
                        num.Enabled = !auto;
                        state.Text = auto ? $"自动 · {autoValue()} {unit}" : $"手动 · {(int)num.Value} {unit}";
                        state.ForeColor = auto ? T.TxTertiary : T.TxSecondary;
                    }
                    finally
                    {
                        syncing = false;
                    }
                    onChanged?.Invoke();
                }

                toggle.CheckedChanged += (_, _) => Sync();
                num.ValueChanged += (_, _) => Sync();

                box.Controls.Add(toggle);
                box.Controls.Add(num);
                box.Controls.Add(state);
                Sync();
                return (Sync, box);
            }

            // 自动列数：≤3 个功能单列、4–8 个两列、更多三列
            int AutoCols() => _cardCount <= 3 ? 1 : _cardCount <= 8 ? 2 : 3;

            // 自动行数：放下所有卡片，最后一行正好铺满时再补一行（留白 + 拖动落点）。
            // ⚠ 这里必须按**当前实际列数**算：手填 3 列时自动行数就是 3 行，
            //   早先写成「按自动列数算」，于是手动 3 列却显示「自动 · 4 行」（2026-10-28 用户报的 bug）。
            int AutoRows(int cols)
            {
                int c = Math.Max(1, cols);
                int need = Math.Max(1, (_cardCount + c - 1) / c);
                return need + (_cardCount > 0 && _cardCount % c == 0 ? 1 : 0);
            }

            int EffectiveCols() => numCols!.Value > 0 ? (int)numCols.Value : AutoCols();

            // 0 = 自动（胶囊开关开着的时候），1–6 = 手动
            numCols = new NumericUpDown
            {
                Minimum = 0, Maximum = 6,
                Value = Math.Clamp(_s.CardColumns, 0, 6),
            };

            Action syncRows = () => { };
            var colsRow = AutoRow(numCols, AutoCols, "列", onChanged: () => syncRows());
            Row("每行几列", colsRow.Box, "自动：≤3 个功能单列、4–8 个两列、更多三列。关掉开关就能手填 1–6");

            numRows = new NumericUpDown
            {
                Minimum = 0, Maximum = 10,
                Value = Math.Clamp(_s.CardRows, 0, 10),
            };
            var rowsRow = AutoRow(numRows, () => AutoRows(EffectiveCols()), "行");
            syncRows = rowsRow.Sync;
            Row("显示几行", rowsRow.Box,
                "自动 = 放下所有卡片；最后一行正好铺满时再补一行空着（留白，也方便拖过去调位置）");

            // ---- 运行日志 ----
            Section("运行日志");
            numLog = new NumericUpDown
            {
                Minimum = 1, Maximum = 20,
                Value = Math.Clamp(_s.LogRows, 1, 20),
                Width = 56,
                Height = T.ControlH,
                TextAlign = HorizontalAlignment.Center,
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            };
            var logBox = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0),
                BackColor = T.BgBase,
            };
            logBox.Controls.Add(numLog);
            Row("显示行数", logBox, "默认 4 行。日志只记「有变化的事」，调大能多留几条");
        }

        // ---- 插件设置（默认可见项）----
        // 顺序与卡片一致：按 order 从小到大。没有 always 项的插件不占位。
        foreach (var sec in _sections)
        {
            var always = sec.Schemas.Where(x => x.Show != "dev").ToList();
            if (always.Count == 0) continue;
            Section(sec.PluginName);
            foreach (var sc in always)
                Row(sc.Label, MakeInput(sc, sec.Store), sc.Note);
        }

        // ---- 开发者选项容器：默认收起 ----
        // 采样接口、排障项这些塞进折叠区，点标题才展开。
        var devHost = new Panel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Visible = false, BackColor = T.BgBase,
            Padding = new Padding(T.Sp4, 0, 0, T.Sp2),
        };
        var devTbl = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, BackColor = T.BgBase,
        };
        devTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));
        devTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
        devHost.Controls.Add(devTbl);

        void SectionD(string text) => SectionIn(devTbl, text);
        void RowD(string label, Control input, string tip = "") => RowIn(devTbl, label, input, tip);

        void SectionIn(TableLayoutPanel host, string text)
        {
            var l = new Label
            {
                Text = text, AutoSize = false, Height = T.ControlH, Dock = DockStyle.Top,
                ForeColor = T.TxTertiary,
                Font = T.Section(),
                TextAlign = ContentAlignment.MiddleLeft,
            };
            host.Controls.Add(l, 0, host.RowCount - 0);
            host.SetColumnSpan(l, 2);
            host.RowCount++;
            host.RowStyles.Add(new RowStyle(SizeType.Absolute, T.ControlH + T.Sp2));
        }

        void RowIn(TableLayoutPanel host, string label, Control input, string tip = "")
        {
            var l = new Label
            {
                Text = label, AutoSize = false, Height = T.ControlH, Dock = DockStyle.Top,
                ForeColor = T.TxSecondary, TextAlign = ContentAlignment.MiddleLeft,
            };
            input.Dock = DockStyle.Top;
            input.Height = T.ControlH;
            host.Controls.Add(l, 0, host.RowCount - 0);
            host.Controls.Add(input, 1, host.RowCount - 0);
            host.RowCount++;
            host.RowStyles.Add(new RowStyle(SizeType.Absolute, T.ControlH + T.Sp1));

            if (!string.IsNullOrEmpty(tip))
            {
                var t = new Label
                {
                    Text = tip, AutoSize = false, Height = 20, Dock = DockStyle.Top,
                    ForeColor = T.TxTertiary,
                    Font = T.Meta(),
                };
                host.Controls.Add(t, 0, host.RowCount - 0);
                host.SetColumnSpan(t, 2);
                host.RowCount++;
                host.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
            }
        }

        NumericUpDown Num(int min, int max, int val)
        {
            return new NumericUpDown
            {
                Minimum = min, Maximum = max, Value = val,
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            };
        }

        TextBox Field(string text) => new()
        {
            Text = text, BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            BorderStyle = BorderStyle.FixedSingle,
        };

        CheckBox Check(string text, bool on) => new()
        {
            Text = text, Checked = on, ForeColor = T.TxPrimary,
            Height = T.ControlH, Dock = DockStyle.Top,
        };

        SectionD("采样与订阅");
        var cbWs = Check("用 WebSocket 订阅", _s.UseWebSocket);
        var numPoll = Num(1, 60, _s.PollIntervalSec);
        var numSubPoll = Num(1, 120, _s.SubscribedPollSec);
        RowD("订阅推送", cbWs, "阶段变化实时推送；关掉就退回纯轮询");
        RowD("轮询间隔（秒）", numPoll, "订阅未连上时用这个；也是窗口检测的频率");
        RowD("订阅后轮询（秒）", numSubPoll, "订阅已连上时放慢到这个，只作兜底");

        SectionD("接口路径（国服与外服不同，实测可改）");
        var tbPhase = Field(_s.PhaseEndpoint);
        var tbEog = Field(_s.EogEndpoint);
        var tbSess = Field(_s.SessionEndpoint);
        var numTimeout = Num(500, 30000, _s.HttpTimeoutMs);
        RowD("阶段接口", tbPhase, "实测国服返回字符串，例如 \"None\"（大厅）");
        RowD("结算接口", tbEog, "国服没有 /lol-end-of-game/v1/state（404 Invalid URI format）");
        RowD("会话接口", tbSess, "对局/结算时里面带 phase 字段，作为辅助判断");
        RowD("请求超时（毫秒）", numTimeout, "本机 4 秒够用；调大可避免误报超时");

        SectionD("客户端位置");
        var tbPath = Field(_s.ClientPathHint);
        RowD("安装目录（可留空）", tbPath, "自动找不到时才需要填，填客户端安装目录，例如 D:\\Games\\League of Legends");

        SectionD("手感");
        var strengthHost = new Panel { BackColor = T.BgBase, Height = T.ControlH, Dock = DockStyle.Top };
        var tbStrength = new TrackBar
        {
            Minimum = 0, Maximum = 100, Value = Math.Clamp(_s.PressStrength, 0, 100),
            Dock = DockStyle.Fill, TickStyle = TickStyle.None, BackColor = T.BgBase,
        };
        var lblStrength = new Label
        {
            Text = tbStrength.Value + "%", Width = 42, Dock = DockStyle.Right,
            ForeColor = T.TxPrimary, Font = T.Meta(), TextAlign = ContentAlignment.MiddleRight,
        };
        tbStrength.ValueChanged += (_, _) => lblStrength.Text = tbStrength.Value + "%";
        // Fill 的滑杆要先 Add 才拿得到剩余宽度，读数标签后 Add 会先贴住右缘
        strengthHost.Controls.Add(tbStrength);
        strengthHost.Controls.Add(lblStrength);
        RowD("按下力度", strengthHost, "按下去的反馈强度。100 = 夸张，0 = 几乎没反应");

        // ---- 各插件的 dev 项 ----
        foreach (var sec in _sections)
        {
            var devs = sec.Schemas.Where(x => x.Show == "dev").ToList();
            if (devs.Count == 0) continue;
            SectionD($"{sec.PluginName}（详细）");
            foreach (var sc in devs)
                RowD(sc.Label, MakeInput(sc, sec.Store), sc.Note);
        }

        // 折叠开关放在默认表最后一行的位置，展开的内容紧跟在它下面
        // 开发者选项默认收起，且不放大按钮 —— 只留一行小字提示快捷键。
        devHost.Visible = false;
        var btnDev = new Button
        {
            Text = "[Ctrl+`] 打开开发者选项（混乱）", Height = T.ControlH, Dock = DockStyle.Top,
            FlatStyle = FlatStyle.Flat, BackColor = T.BgBase, ForeColor = T.TxTertiary,
            Font = T.Meta(), TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.Hand,
        };
        btnDev.FlatAppearance.BorderSize = 0;
        btnDev.FlatAppearance.MouseOverBackColor = T.BgOverlay;
        btnDev.FlatAppearance.MouseDownBackColor = T.BgPress;
        void ToggleDev()
        {
            bool open = !devHost.Visible;
            devHost.Visible = open;
            btnDev.Text = open ? "[-] 收起开发者选项" : "[Ctrl+`] 打开开发者选项（混乱）";
            btnDev.ForeColor = open ? T.TxSecondary : T.TxTertiary;
        }
        btnDev.Click += (_, _) => ToggleDev();
        _toggleDev = ToggleDev;
        tbl.Controls.Add(btnDev, 0, tbl.RowCount - 0);

        // 开发者选项默认完全不可见：入口由 config.json 的 "ShowDevOptions" 控制
        // （里面全是排障项，日常用户不该看见，更不该不小心点进去改坏）。
        // 没授权时连 Ctrl+` 快捷键一并失效，不留后门。
        if (!_s.ShowDevOptions)
        {
            btnDev.Visible = false;
            devHost.Visible = false;
            _toggleDev = null;
        }
        tbl.SetColumnSpan(btnDev, 2);
        tbl.RowCount++;
        tbl.RowStyles.Add(new RowStyle(SizeType.Absolute, T.ControlH + T.Sp2));

        // Dock.Top 从集合末尾往回停靠：devHost 先 Add 才会落到 tbl 下面
        root.Controls.Add(devHost);
        root.Controls.Add(tbl);

        // 渲染缩放挪到这里：它是排障信息，不该占主界面一行
        int percent = (int)Math.Round(DeviceDpi * 100.0 / 96.0);
        var hint = new Label
        {
            Text = $"需要 .NET 9 桌面运行时 ｜ 当前渲染缩放 {percent}%",
            AutoSize = false, Dock = DockStyle.Bottom, Height = 22,
            ForeColor = T.TxTertiary, Font = T.Meta(),
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(T.PadOuter, 4, 0, 0),
        };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft,
            BackColor = T.BgRaised, Padding = new Padding(0, T.Sp3, T.PadOuter, 0),
        };
        var ok = new Button
        {
            Text = "保存", Width = 96, Height = T.ControlH, FlatStyle = FlatStyle.Flat,
            // 品牌金 + 深色字，对比度 7.6:1（白字只有 4.0:1，不达标）
            BackColor = T.Accent, ForeColor = T.BgBase, Font = T.BodyBold(),
            DialogResult = DialogResult.OK, Cursor = Cursors.Hand,
        };
        ok.FlatAppearance.BorderSize = 0;
        var cancel = new Button
        {
            Text = "取消", Width = 96, Height = T.ControlH, FlatStyle = FlatStyle.Flat,
            BackColor = T.BgRaised, ForeColor = T.TxSecondary,
            DialogResult = DialogResult.Cancel, Cursor = Cursors.Hand,
        };
        cancel.FlatAppearance.BorderColor = T.BdStrong;
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        Controls.Add(root);
        Controls.Add(hint);
        Controls.Add(buttons);

        ok.Click += (_, _) =>
        {
            // —— 宿主全局项 ——
            _s.UseWebSocket = cbWs.Checked;
            _s.PollIntervalSec = (int)numPoll.Value;
            _s.SubscribedPollSec = (int)numSubPoll.Value;
            _s.PhaseEndpoint = tbPhase.Text.Trim();
            _s.EogEndpoint = tbEog.Text.Trim();
            _s.SessionEndpoint = tbSess.Text.Trim();
            _s.HttpTimeoutMs = (int)numTimeout.Value;
            _s.ClientPathHint = tbPath.Text.Trim();
            _s.PressStrength = tbStrength.Value;

            // —— 功能开关 / 卡片列数（右键单插件进来时不动，避免只写了一半）——
            if (_showFunctions)
            {
                _s.DisabledPlugins = _draftDisabled.ToList();
            }
            if (numCols is not null) _s.CardColumns = (int)numCols.Value;
            if (numRows is not null) _s.CardRows = (int)numRows.Value;
            if (numLog is not null) _s.LogRows = Math.Clamp((int)numLog.Value, 1, 20);

            // —— 插件项：按绑定写回各自的 settings.json ——
            foreach (var (input, store, sc) in _bind)
                WriteBack(input, store, sc);
            foreach (var sec in _sections)
                sec.Store.Save();
        };
    }

    // ---------- schema → 控件 / 控件 → 值 ----------

    private static int SchemaInt(JsonElement? d)
    {
        try { return d.HasValue && d.Value.ValueKind == JsonValueKind.Number ? d.Value.GetInt32() : 0; }
        catch { return 0; }
    }

    private static double SchemaDouble(JsonElement? d)
    {
        try { return d.HasValue && d.Value.ValueKind == JsonValueKind.Number ? d.Value.GetDouble() : 0d; }
        catch { return 0d; }
    }

    private static string SchemaText(JsonElement? d)
    {
        try { return d.HasValue && d.Value.ValueKind == JsonValueKind.String ? d.Value.GetString() ?? "" : ""; }
        catch { return ""; }
    }

    /// <summary>按 schema 类型造控件，并读初始值。同时登记写回绑定。</summary>
    private Control MakeInput(SettingSchema sc, IPluginSettings store)
    {
        double lo = sc.Min ?? 0, hi = sc.Max ?? 999999;
        Control input = (sc.Type ?? "text").ToLowerInvariant() switch
        {
            "bool" => new CheckBox
            {
                Checked = store.Get(sc.Key, sc.Default?.ValueKind == JsonValueKind.True),
                ForeColor = T.TxPrimary,
            },
            "int" => new NumericUpDown
            {
                Minimum = (decimal)lo,
                Maximum = (decimal)hi,
                Value = Math.Clamp(store.Get(sc.Key, SchemaInt(sc.Default)),
                                   (decimal)lo, (decimal)hi),
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            },
            "number" => new NumericUpDown
            {
                Minimum = (decimal)lo,
                Maximum = (decimal)hi,
                DecimalPlaces = 3, Increment = 0.005m,
                Value = (decimal)Math.Clamp(store.Get(sc.Key, SchemaDouble(sc.Default)), lo, hi),
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            },
            "choice" => new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
            },
            _ => new TextBox
            {
                Text = store.Get(sc.Key, SchemaText(sc.Default)),
                BackColor = T.BgSunken, ForeColor = T.TxPrimary,
                BorderStyle = BorderStyle.FixedSingle,
            },
        };

        if (input is ComboBox cb && sc.Options is not null)
        {
            cb.Items.AddRange(sc.Options.ToArray());
            var cur = store.Get(sc.Key, sc.Options.Count > 0 ? sc.Options[0] : "");
            if (!string.IsNullOrEmpty(cur) && cb.Items.Contains(cur)) cb.SelectedItem = cur;
            else if (cb.Items.Count > 0) cb.SelectedIndex = 0;
        }

        _bind.Add((input, store, sc));
        return input;
    }

    private static void WriteBack(Control input, IPluginSettings store, SettingSchema sc)
    {
        switch ((sc.Type ?? "text").ToLowerInvariant())
        {
            case "bool":
                if (input is CheckBox c) store.Set(sc.Key, c.Checked);
                break;
            case "int":
                if (input is NumericUpDown n) store.Set(sc.Key, (int)n.Value);
                break;
            case "number":
                if (input is NumericUpDown d) store.Set(sc.Key, (double)d.Value);
                break;
            case "choice":
                if (input is ComboBox cm) store.Set(sc.Key, cm.SelectedItem?.ToString() ?? "");
                break;
            default:
                if (input is TextBox t) store.Set(sc.Key, t.Text.Trim());
                break;
        }
    }

    /// <summary>
    /// 功能列表的显示顺序：先按 config 里存的 CardOrder，没列到的保持插件 order 次序。
    /// 数据源是「全部已知插件」（含已停用/失败），不是只有 Active 的 _sections。
    /// </summary>
    private List<(string Id, string Name)> OrderedKnownPlugins()
    {
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _s.CardOrder.Count; i++)
            rank[_s.CardOrder[i]] = i;

        return _known
            .Select((item, idx) => (item, idx))
            .OrderBy(t => rank.TryGetValue(t.item.Id, out int r) ? r : int.MaxValue)
            .ThenBy(t => t.idx)
            .Select(t => t.item)
            .ToList();
    }

    /// <summary>
    /// Ctrl+`（反引号）＝切换开发者选项。
    /// 选它的理由：游戏内不会按到这个组合；60% 小键盘也有 ` 键；不和 Ctrl+Shift+D 冲突。
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Oemtilde))
        {
            _toggleDev?.Invoke();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
