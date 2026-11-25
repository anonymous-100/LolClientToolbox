using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using LolClientToolbox.Plugins;

namespace LolClientToolbox;

/// <summary>
/// 插件管理窗 —— 热插拔的用户入口。
///
/// 这里能做的事：启用/停用（立即生效）、重载、打开目录、从文件夹安装、重新扫描。
/// 但**最重要的操作不在按钮上**：把插件文件夹直接拷进 plugins/，1~3 秒后卡片自动出现。
/// 窗口顶部的说明就是写给用户看这件事的。
/// </summary>
internal sealed class PluginsForm : Form
{
    private readonly PluginManager _mgr;
    private readonly Settings _settings;
    private readonly string _appDir;

    private readonly Label _summary;
    private readonly FlowLayoutPanel _list;
    /// <summary>按钮操作期间挂起列表重建：Manager 会同步回调 RefreshList，
    /// 在 Click 调用栈里把当前按钮 Dispose 掉会让 WinForms 抛异常（2026-11-25 审查发现）。</summary>
    private bool _suppressRefresh;
    private bool _refreshPending;

    public PluginsForm(PluginManager mgr, Settings settings, string appDir)
    {
        _mgr = mgr;
        _settings = settings;
        _appDir = appDir;

        T.DarkTitle(this);
        Text = "插件管理";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(720, 420);
        ClientSize = new Size(860, 620);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = T.BgBase;
        ForeColor = T.TxPrimary;
        Font = T.Body();
        MaximizeBox = true;
        MinimizeBox = false;

        // ---------- 顶部说明 ----------
        var head = new Panel { Dock = DockStyle.Top, Height = 86, BackColor = T.BgBase, Padding = new Padding(T.PadOuter, 12, T.PadOuter, 0) };
        var title = new Label
        {
            Text = "插件 · 运行中管理",
            Dock = DockStyle.Top, Height = 26, AutoSize = false,
            Font = T.Title(), ForeColor = T.TxPrimary,
        };
        var tip = new Label
        {
            Text = "把插件文件夹（含 plugin.json）拷进下面的目录即可，1~3 秒内自动加载，不用重启；覆盖同名 dll 会自动换成新版本。",
            Dock = DockStyle.Top, Height = 20, AutoSize = false,
            Font = T.Meta(), ForeColor = T.TxTertiary,
        };
        var pathRow = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = T.BgBase };
        var path = new Label
        {
            Text = mgr.Root, Dock = DockStyle.Fill, AutoSize = false,
            Font = T.Meta(), ForeColor = T.TxSecondary,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        var open = MakeButton("打开目录", 92, primary: false);
        open.Dock = DockStyle.Right;
        open.Click += (_, _) => OpenFolder(mgr.Root);
        pathRow.Controls.Add(path);
        pathRow.Controls.Add(open);
        head.Controls.Add(pathRow);
        head.Controls.Add(tip);
        head.Controls.Add(title);

        // ---------- 汇总 ----------
        var summaryHost = new Panel { Dock = DockStyle.Top, Height = 34, BackColor = T.BgBase, Padding = new Padding(T.PadOuter, 4, T.PadOuter, 4) };
        _summary = new Label
        {
            Dock = DockStyle.Fill, AutoSize = false, Font = T.MetaBold(),
            ForeColor = T.TxSecondary, TextAlign = ContentAlignment.MiddleLeft,
        };
        summaryHost.Controls.Add(_summary);

        // ---------- 列表 ----------
        _list = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = T.BgBase,
            Padding = new Padding(T.PadOuter, 0, T.PadOuter, T.Sp3),
        };

        // ---------- 底部 ----------
        var bottom = new Panel
        {
            Dock = DockStyle.Bottom, Height = 58, BackColor = T.BgRaised,
            Padding = new Padding(T.PadOuter, 12, T.PadOuter, 12),
        };
        var close = MakeButton("关闭", 88, primary: false);
        close.Dock = DockStyle.Right;
        close.Click += (_, _) => Close();

        var install = MakeButton("从文件夹安装…", 132, primary: true);
        install.Dock = DockStyle.Left;
        install.Click += (_, _) => InstallFromFolder();

        var rescan = MakeButton("重新扫描", 100, primary: false);
        rescan.Dock = DockStyle.Left;
        rescan.Click += (_, _) =>
        {
            RunSuppressed(() => _mgr.Reconcile("手动重新扫描"));
            RefreshLater();
        };

        var spacer = new Panel { Dock = DockStyle.Left, Width = 8, BackColor = T.BgRaised };
        bottom.Controls.Add(close);
        bottom.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8, BackColor = T.BgRaised });
        bottom.Controls.Add(install);
        bottom.Controls.Add(spacer);
        bottom.Controls.Add(rescan);

        Controls.Add(_list);
        Controls.Add(summaryHost);
        Controls.Add(head);
        Controls.Add(bottom);

        RefreshList();
    }

    /// <summary>标题栏暗色必须在句柄创建后设置一次（构造函数里还没有句柄）。</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        T.DarkTitle(this);
    }

    // ================= 列表 =================
    /// <summary>由主窗体在插件集合变化时调用（保证窗口开着也能实时刷新）。</summary>
    public void RefreshList()
    {
        if (IsDisposed) return;
        if (_suppressRefresh) { _refreshPending = true; return; }
        if (InvokeRequired) { try { BeginInvoke(new Action(RefreshList)); } catch { } return; }

        int scroll = _list.VerticalScroll.Value;
        var slots = _mgr.Slots
            .OrderBy(s => s.Manifest.Order)
            .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _list.SuspendLayout();
        try
        {
            foreach (Control c in _list.Controls.Cast<Control>().ToArray()) c.Dispose();
            _list.Controls.Clear();

            foreach (var slot in slots) _list.Controls.Add(BuildRow(slot));
            if (slots.Count == 0) _list.Controls.Add(EmptyHint());
        }
        finally
        {
            _list.ResumeLayout();
        }
        try { _list.VerticalScroll.Value = Math.Min(scroll, _list.VerticalScroll.Maximum); } catch { }

        int active = slots.Count(s => s.State == PluginState.Active);
        int off = slots.Count(s => s.State == PluginState.Disabled);
        int bad = slots.Count(s => s.State is PluginState.Failed or PluginState.Zombie);
        _summary.Text = $"运行中 {active} ｜ 已停用 {off} ｜ 异常 {bad} ｜ 目录监听：{(_mgr.IsWatching ? "已开启，改动自动生效" : "未开启（用「重新扫描」）")}";
        _summary.ForeColor = bad > 0 ? T.Warning : T.TxSecondary;
    }

    private Control EmptyHint() => new Label
    {
        Text = "还没有插件。点左下角「从文件夹安装…」，或把插件文件夹直接拷进上面的目录。",
        AutoSize = false, Width = 760, Height = 40,
        ForeColor = T.TxTertiary, Font = T.Meta(),
        Margin = new Padding(0, 8, 0, 0),
    };

    private Control BuildRow(PluginSlot slot)
    {
        var row = new TableLayoutPanel
        {
            ColumnCount = 3,
            Width = Math.Max(600, _list.ClientSize.Width - T.PadOuter * 2 - 24),
            Height = string.IsNullOrEmpty(slot.LastError) ? 74 : 96,
            BackColor = T.BgRaised,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(12, 8, 12, 8),
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        // ---- 左侧文字 ----
        var textHost = new Panel { Dock = DockStyle.Fill, BackColor = T.BgRaised };
        var name = new Label
        {
            Text = slot.Name + (string.IsNullOrWhiteSpace(slot.Manifest.Version) ? "" : "  v" + slot.Manifest.Version),
            Dock = DockStyle.Top, Height = 24, AutoSize = false,
            Font = T.Section(), ForeColor = T.TxPrimary,
        };
        var meta = new Label
        {
            Text = $"{slot.Id} · 第 {Math.Max(0, slot.Generation)} 代"
                   + (slot.LoadedAt == DateTime.MinValue ? "" : $" · 加载于 {slot.LoadedAt:HH:mm:ss}")
                   + (slot.StopMs > 0 ? $" · 上次 Stop {slot.StopMs} ms" : ""),
            Dock = DockStyle.Top, Height = 18, AutoSize = false,
            Font = T.Meta(), ForeColor = T.TxTertiary,
        };
        textHost.Controls.Add(meta);
        textHost.Controls.Add(name);

        if (!string.IsNullOrEmpty(slot.LastError))
        {
            var err = new Label
            {
                Text = slot.LastError,
                Dock = DockStyle.Top, Height = 20, AutoSize = false,
                Font = T.Meta(), ForeColor = slot.State == PluginState.Zombie ? T.Warning : T.Error,
                AutoEllipsis = true,
            };
            textHost.Controls.Add(err);
            err.BringToFront();
        }

        // ---- 状态徽章 ----
        var badge = new Label
        {
            Text = PluginStateText.Of(slot.State),
            AutoSize = false, Width = 96, Height = 24,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = T.MetaBold(),
            ForeColor = StateColor(slot.State),
            BackColor = T.BgSunken,
            Margin = new Padding(8, 6, 8, 0),
        };

        // ---- 按钮 ----
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = T.BgRaised,
            Margin = new Padding(0, 2, 0, 0),
        };

        bool canOperate = slot.State is PluginState.Active or PluginState.Disabled or PluginState.Failed;
        if (canOperate)
        {
            bool disabled = slot.State == PluginState.Disabled;
            var toggle = MakeButton(disabled ? "启用" : "停用", 72, primary: false);
            toggle.Click += (_, _) => Toggle(slot);
            buttons.Controls.Add(toggle);

            var reload = MakeButton("重载", 72, primary: false);
            reload.Click += (_, _) =>
            {
                bool ok = false;
                RunSuppressed(() => ok = _mgr.Reload(slot.Id));
                if (!ok) RefreshLater();     // 校验失败时旧版继续跑，也要把状态刷一下
            };
            buttons.Controls.Add(reload);

            var dir = MakeButton("目录", 64, primary: false);
            dir.Click += (_, _) => OpenFolder(slot.Folder);
            buttons.Controls.Add(dir);
        }
        else if (slot.State == PluginState.Zombie)
        {
            var hint = new Label
            {
                Text = "旧代际未回收（不影响使用）", AutoSize = true,
                Font = T.Meta(), ForeColor = T.TxTertiary,
                Margin = new Padding(0, 8, 0, 0),
            };
            buttons.Controls.Add(hint);
        }

        row.Controls.Add(textHost, 0, 0);
        row.Controls.Add(badge, 1, 0);
        row.Controls.Add(buttons, 2, 0);
        return row;
    }

    private static Color StateColor(PluginState s) => s switch
    {
        PluginState.Active => T.Success,
        PluginState.Disabled => T.TxTertiary,
        PluginState.Failed => T.Error,
        PluginState.Zombie => T.Warning,
        PluginState.Staging => T.Info,
        _ => T.TxSecondary,
    };

    // ================= 操作 =================

    /// <summary>
    /// 在「先别刷界面」的保护下执行插件操作，结束后延后一帧刷新列表。
    /// </summary>
    private void RunSuppressed(Action action)
    {
        _suppressRefresh = true;
        try { action(); }
        finally
        {
            _suppressRefresh = false;
            if (_refreshPending) { _refreshPending = false; RefreshLater(); }
        }
    }

    private void RefreshLater()
    {
        try { BeginInvoke(new Action(RefreshList)); } catch { /* 窗口已关 */ }
    }

    private void Toggle(PluginSlot slot)
    {
        bool becomeDisabled = slot.State != PluginState.Disabled;
        var ids = new List<string>(_settings.DisabledPlugins);
        if (becomeDisabled)
        {
            if (!ids.Contains(slot.Id, StringComparer.OrdinalIgnoreCase)) ids.Add(slot.Id);
        }
        else
        {
            ids.RemoveAll(x => string.Equals(x, slot.Id, StringComparison.OrdinalIgnoreCase));
        }

        _settings.DisabledPlugins = ids;
        _settings.Save(_appDir);
        RunSuppressed(() => _mgr.SetDisabled(ids, becomeDisabled ? $"{slot.Name} 已停用" : $"{slot.Name} 已启用"));
        RefreshLater();
    }

    private void InstallFromFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择插件文件夹（里面要有 plugin.json）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var src = dlg.SelectedPath;
        var mf = Path.Combine(src, "plugin.json");
        if (!File.Exists(mf))
        {
            MessageBox.Show(this, "这个文件夹里没有 plugin.json，不像是一个插件。", "安装插件",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string id;
        try { id = ManifestJson.Read(mf)?.Id ?? ""; }
        catch (Exception ex)
        {
            MessageBox.Show(this, "plugin.json 读不出：" + ex.Message, "安装插件",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (string.IsNullOrWhiteSpace(id))
        {
            MessageBox.Show(this, "plugin.json 里没有 id。", "安装插件",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var dst = Path.Combine(_mgr.Root, id);
        if (Directory.Exists(dst))
        {
            MessageBox.Show(this,
                $"plugins 目录里已经有 {id} 了。\n\n热更新不需要走这里 —— 直接把新 dll 覆盖进它原来那个文件夹，工具箱会自动重载。",
                "安装插件", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            CopyDirectory(src, dst);
            RunSuppressed(() => _mgr.Reconcile("安装插件 " + id));
            RefreshLater();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "安装失败：" + ex.Message, "安装插件",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch { /* 打不开资源管理器不算错误 */ }
    }

    // ================= 控件样式 =================

    private static Button MakeButton(string text, int width, bool primary)
    {
        var b = new Button
        {
            Text = text,
            Width = width,
            Height = T.ControlH,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? T.Accent : T.BgOverlay,
            ForeColor = primary ? T.BgBase : T.TxPrimary,
            Font = primary ? T.BodyBold() : T.Body(),
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0),
        };
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = T.BdStrong;
        return b;
    }
}
