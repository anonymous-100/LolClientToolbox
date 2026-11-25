using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>给宿主设置窗用的「一个插件的设置分区」。</summary>
internal sealed class PluginSettingsSection
{
    public string PluginId = "";
    public string PluginName = "";
    public IPluginSettings Store = null!;
    public List<SettingSchema> Schemas = new();
}

/// <summary>一次卸载的回收审计结果（给 --plugin-audit 和排查用）。</summary>
internal sealed class UnloadAudit
{
    public string Id = "";
    public string Name = "";
    public int Generation;
    public int StopMs;
    /// <summary>整段卸载（Stop + 关窗 + 摘卡）的耗时；StopMs 只算插件自己的 Stop()。</summary>
    public int TotalMs;
    public bool Collected;
    public string Reason = "";
    public DateTime At = DateTime.Now;
    public override string ToString() =>
        $"{Id} 第 {Generation} 代 {(Collected ? "已回收" : "未回收")}（{Reason}）";
}

/// <summary>
/// 插件总管（API v2）：扫描 / 加载 / 卸载 / 重载 / 监听目录 / 扇出事件。
///
/// 与 v1 最大的区别：**插件是运行时可增删的**。
///   · 每个插件一代一个可回收 ALC，dll 用内存流加载（不锁文件）；
///   · 插件的卡片与所有订阅都登记在 PluginSlot 名下，卸载时逐项摘除；
///   · 覆盖 dll 时先在新 ALC 里跑通「加载→实例化→Init」，通过后才停旧装新，
///     新版本坏了就继续跑旧版本（影子校验）；
///   · 目录变化由 FileSystemWatcher + 防抖 + 全量对账处理。
///
/// 线程约定：所有生命周期操作（加载/卸载/重排）都在 UI 线程执行；
/// Fire* / FindService 可能被后台线程调用，内部用锁取快照。
/// </summary>
internal sealed class PluginManager : IDisposable
{
    private readonly IPluginHost _host;
    private readonly Action<LogLevel, string, string> _log;
    private readonly string _root;

    private readonly object _gate = new();
    private readonly List<PluginSlot> _slots = new();
    private readonly List<UnloadAudit> _unloadAudits = new();
    private CardAdapter[] _cards = Array.Empty<CardAdapter>();
    private HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    private int _generationSeq;
    private bool _allStarted;
    private bool _shuttingDown;
    private bool _reconciling;
    private bool _reconcilePending;

    private FileSystemWatcher? _watcher;
    private System.Windows.Forms.Timer? _debounce;
    private SynchronizationContext? _uiCtx;

    /// <summary>宿主界面订阅：卡片/插件集合发生变化（在 UI 线程触发）。</summary>
    public event Action? Changed;

    public PluginManager(IPluginHost host, Action<LogLevel, string, string> log, string pluginsRoot)
    {
        _host = host;
        _log = log;
        _root = pluginsRoot;
    }

    public string Root => _root;

    /// <summary>当前已发布的卡片（只来自 Active 插件）。返回快照，可安全遍历。</summary>
    public IReadOnlyList<CardAdapter> Cards => _cards;

    /// <summary>当前所有已知插件（含停用/失败/僵尸）。返回快照。</summary>
    public IReadOnlyList<PluginSlot> Slots
    {
        get { lock (_gate) return _slots.ToArray(); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _slots.Count(s => s.State == PluginState.Active); }
    }

    /// <summary>是否正在监听目录（自测/无界面场景可能没开）。</summary>
    public bool IsWatching => _watcher is not null;

    /// <summary>最近 200 次卸载的回收审计（新→旧），给插件管理和自动化审计用。</summary>
    public IReadOnlyList<UnloadAudit> UnloadAudits
    {
        get { lock (_gate) return _unloadAudits.ToArray(); }
    }

    // ================= 启动 / 关闭 =================

    /// <summary>
    /// 首次扫描并加载（构造期调用，UI 线程）。此时卡片已注册但 Start 还没调 ——
    /// 和 v1 一样，等主窗体 Shown 后再 StartAll，保证插件不会在界面没准备好时弹窗。
    /// </summary>
    public void LoadInitial(IReadOnlyCollection<string>? disabled)
    {
        _disabled = new HashSet<string>(disabled ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        try { Directory.CreateDirectory(_root); }
        catch (Exception ex) { _log(LogLevel.Error, "插件", $"插件目录创建失败：{ex.Message}"); }

        PreloadSharedRuntime(_root);
        Reconcile("启动扫描", quiet: true);
    }

    /// <summary>启动所有已加载插件（主窗体 Shown 后调用）。</summary>
    public void StartAll()
    {
        _allStarted = true;
        foreach (var slot in Slots.Where(s => s.State == PluginState.Active))
            SafeStart(slot);
    }

    /// <summary>程序退出：停掉监听、依次 Stop（不做 GC 校验，退出不差这点时间）。</summary>
    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        StopWatching();

        foreach (var slot in Slots.Where(s => s.State == PluginState.Active))
        {
            using (StopWatchdog.Begin(slot, _log))
            {
                try { slot.Instance?.Stop(); }
                catch (Exception ex) { _log(LogLevel.Warn, "插件", $"{slot.Name} 退出收尾异常：{ex.Message}"); }
            }
            lock (_gate) slot.DropAssemblyReferences();
            slot.State = PluginState.Disabled;
        }
        lock (_gate) { _slots.Clear(); _cards = Array.Empty<CardAdapter>(); }
    }

    public void Dispose() => Shutdown();

    // ================= 目录监听 =================

    /// <summary>开始监听插件目录（主窗体 Shown 后调用，此时消息循环已就绪）。</summary>
    public void StartWatching()
    {
        if (_watcher is not null || _shuttingDown) return;
        _uiCtx = SynchronizationContext.Current;

        _debounce = new System.Windows.Forms.Timer { Interval = 700 };
        _debounce.Tick += (_, _) =>
        {
            _debounce!.Stop();
            Reconcile("目录变化");
        };

        try
        {
            _watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size,
                Filter = "*",
                InternalBufferSize = 64 * 1024,
            };
            _watcher.Changed += (_, e) => OnFileSystemEvent(e.FullPath);
            _watcher.Created += (_, e) => OnFileSystemEvent(e.FullPath);
            _watcher.Deleted += (_, e) => OnFileSystemEvent(e.FullPath);
            _watcher.Renamed += (_, e) => { OnFileSystemEvent(e.OldFullPath); OnFileSystemEvent(e.FullPath); };
            _watcher.Error += (_, e) =>
            {
                _log(LogLevel.Warn, "插件", $"目录监听异常（将全量重扫）：{e.GetException().Message}");
                Post(() => Reconcile("监听异常后重扫"));
            };
            _watcher.EnableRaisingEvents = true;
            _log(LogLevel.Info, "插件", "热插拔已启用：往 plugins 目录放/换/删插件会自动生效");
        }
        catch (Exception ex)
        {
            _log(LogLevel.Error, "插件", $"目录监听启动失败（只能手动刷新）：{ex.Message}");
        }
    }

    public void StopWatching()
    {
        try
        {
            if (_watcher is not null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); }
            _watcher = null;
            _debounce?.Stop();
            _debounce?.Dispose();
            _debounce = null;
        }
        catch { /* 退出路径 */ }
    }

    private void OnFileSystemEvent(string path)
    {
        if (_shuttingDown || string.IsNullOrEmpty(path)) return;
        if (!IsInteresting(path)) return;
        Post(() =>
        {
            if (_shuttingDown) return;
            // 重新计时：一次复制会打出一串事件，等目录彻底安静 700ms 再对账
            _debounce?.Stop();
            _debounce?.Start();
        });
    }

    private static bool IsInteresting(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0) return true;                      // 目录事件
        if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.StartsWith("~", StringComparison.Ordinal)) return false;   // Office/编辑器临时文件

        // 目录改名/新增/删除时，路径本身没有扩展名 —— 必须放行，
        // 否则「把 accept 改名」不会触发对账（2026-11-25 子 agent 验收发现的 bug）。
        if (Path.GetExtension(name).Length == 0) return true;

        // 只有这三类会影响加载结果：清单、插件程序集、依赖清单。
        // 插件运行时写的数据/缓存 json 不该触发对账（否则可能每秒刷一次）。
        if (name.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)) return true;
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private void Post(Action action)
    {
        if (_shuttingDown) return;
        var ctx = _uiCtx;
        if (ctx is not null)
        {
            // ctx.Post 在消息循环已退出/控件已释放时会抛；调用方是 watcher 线程，
            // 让它冒出去就是进程崩溃，所以这里必须吞住。
            try { ctx.Post(_ => action(), null); }
            catch (Exception ex) { _log(LogLevel.Warn, "插件", "界面调度失败（窗口可能已关闭）：" + ex.Message); }
            return;
        }
        try { action(); } catch (Exception ex) { _log(LogLevel.Error, "插件", "后台调度异常：" + ex.Message); }
    }

    // ================= 对账（发现 → 加载/重载/停用/移除） =================

    /// <summary>
    /// 全量对账：以磁盘为准，把内存里的插件集合调整到一致。
    /// 幂等，可以在任何时刻重复调用（启动、文件变化、手动刷新、设置变更）。
    /// </summary>
    public void Reconcile(string reason, bool quiet = false)
    {
        if (_shuttingDown) return;

        // 重入不是「静默丢弃」，而是「记一笔、本轮结束后补跑」——
        // 否则插件回调里触发的变更会被吞掉（2026-11-25 审查发现）。
        if (_reconciling) { _reconcilePending = true; return; }

        _reconciling = true;
        try
        {
            int round = 0;
            do
            {
                _reconcilePending = false;
                ReconcileOnce(round == 0 ? reason : reason + "（补跑）", quiet && round == 0);
            }
            while (_reconcilePending && !_shuttingDown && ++round < 3);
        }
        finally { _reconciling = false; }
    }

    /// <summary>一轮全量对账（重入保护在外层 Reconcile）。</summary>
    private void ReconcileOnce(string reason, bool quiet)
    {
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] dirs;
            try { dirs = Directory.Exists(_root) ? Directory.GetDirectories(_root) : Array.Empty<string>(); }
            catch (Exception ex)
            {
                _log(LogLevel.Error, "插件", $"扫描插件目录失败：{ex.Message}");
                return;
            }

            foreach (var dir in dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var mfPath = Path.Combine(dir, "plugin.json");
                if (!File.Exists(mfPath)) continue;                 // 不是插件目录（可能是缓存/文档）

                var folderName = Path.GetFileName(dir);
                PluginManifest? m;
                try { m = ManifestJson.Read(mfPath); }
                catch (Exception ex)
                {
                    UpsertBroken(dir, folderName, $"清单读不出：{ex.Message}");
                    continue;
                }
                if (m is null || string.IsNullOrWhiteSpace(m.Id))
                {
                    UpsertBroken(dir, folderName, "清单缺少 id");
                    continue;
                }
                if (!string.Equals(m.Id, folderName, StringComparison.OrdinalIgnoreCase))
                {
                    UpsertBroken(dir, m.Id, $"目录名必须是插件 id（目录={folderName}，清单={m.Id}）");
                    continue;
                }
                if (m.ApiVersion > PluginApi.Version)
                {
                    UpsertBroken(dir, m.Id,
                        $"需要新版工具箱：插件 API v{m.ApiVersion} > 宿主 v{PluginApi.Version}");
                    continue;
                }

                if (!seen.Add(m.Id))
                {
                    // 两个目录声明了同一个 id：只认先扫到的那个（目录名排序），
                    // 否则后面那个每轮对账都会被当成「插件目录变化」重载一次。
                    _log(LogLevel.Warn, "插件",
                        $"{folderName} 与已加载的 {m.Id} 用了同一个 id，本目录被忽略（一个 id 只能有一个目录）");
                    continue;
                }

                var slot = FindSlot(m.Id);
                if (slot is { State: PluginState.Zombie })
                {
                    // 上一代没被回收只是「展示用」的墓碑，不能挡住新版本加载
                    RemoveSlot(slot);
                    slot = null;
                }
                bool disabled = !m.Enabled || _disabled.Contains(m.Id);

                if (disabled)
                {
                    if (slot is { State: PluginState.Active })
                    {
                        UnloadSlot(slot, "已被停用");
                        slot = null;                 // UnloadSlot 会把它从集合里移除
                    }
                    if (slot is null)
                    {
                        // 停用也要留条目：设置窗的「功能」列表靠它把功能重新打开，
                        // 否则关掉之后就再也找不到入口了。
                        AddSlot(new PluginSlot
                        {
                            Manifest = m, Folder = dir, State = PluginState.Disabled,
                            Fingerprint = Fingerprint(dir),
                        });
                    }
                    else if (slot.State == PluginState.Failed) slot.State = PluginState.Disabled;
                    continue;
                }

                if (slot is null)
                {
                    LoadOne(dir, m);
                    continue;
                }

                if (slot.State is PluginState.Disabled)
                {
                    RemoveSlot(slot);
                    LoadOne(dir, m);
                    continue;
                }

                if (slot.State is PluginState.Failed)
                {
                    // 只有文件真的变了才重试，避免每次对账都刷同一条错误
                    var fp = Fingerprint(dir);
                    if (!string.Equals(fp, slot.Fingerprint, StringComparison.Ordinal) ||
                        !SameFolder(slot.Folder, dir))
                    {
                        RemoveSlot(slot);
                        LoadOne(dir, m);
                    }
                    continue;
                }

                if (slot.State != PluginState.Active) continue;      // Staging/Unloading，别插手

                if (!SameFolder(slot.Folder, dir))
                {
                    // 同 id 换了位置（目录被挪走又放回来）：把槽位指向新位置再重载，
                    // 不能用旧路径 —— 旧路径这时候很可能已经不存在了。
                    slot.Folder = dir;
                    ReloadSlot(slot, "插件目录变化");
                    continue;
                }

                var newFp = Fingerprint(dir);
                if (string.Equals(newFp, slot.Fingerprint, StringComparison.Ordinal)) continue;

                if (!m.AutoReload)
                {
                    slot.Fingerprint = newFp;   // 记住新指纹，避免每次都提示
                    _log(LogLevel.Info, "插件",
                        $"{m.DisplayName} 检测到新文件，但清单里 autoReload=false，未自动重载（可在插件管理里手动重载）");
                    continue;
                }

                // 重载风暴刹车：插件往自己目录写 dll（自更新/落依赖/调试）会让指纹反复变化，
                // 变成「写入→重载→再写入」的死循环。10 秒内超过 6 次就先停手。
                var nowUtc = DateTime.UtcNow;
                while (slot.ReloadTimes.Count > 0 && (nowUtc - slot.ReloadTimes.Peek()).TotalSeconds > 10)
                    slot.ReloadTimes.Dequeue();
                if (slot.AutoReloadSuspended || slot.ReloadTimes.Count >= 6)
                {
                    if (!slot.AutoReloadSuspended)
                    {
                        slot.AutoReloadSuspended = true;
                        _log(LogLevel.Warn, "插件",
                            $"{m.DisplayName} 10 秒内自动重载已超过 6 次，暂停自动重载（插件可能在往自己目录写 dll）；" +
                            "在插件管理里点「重载」可恢复");
                    }
                    slot.Fingerprint = newFp;
                    continue;
                }
                slot.ReloadTimes.Enqueue(nowUtc);

                ReloadSlot(slot, "文件更新");
            }

            // 磁盘上已经没有的插件：卸载并移除。
            //
            // ⚠ 判据必须是「目录里真的没有 plugin.json 了」，不能只看 seen ——
            // 清单半写入 / 缺 id / id 被改 / apiVersion 调高 都会让 id 进不了 seen，
            // 若照旧当「目录已移除」卸载，就等于「更新一次 plugin.json 把正在跑的插件干掉」
            // （2026-11-25 独立审查发现的 P1）。
            foreach (var slot in Slots)
            {
                if (seen.Contains(slot.Id)) continue;

                bool stillOnDisk = Directory.Exists(slot.Folder)
                                   && File.Exists(Path.Combine(slot.Folder, "plugin.json"));
                if (stillOnDisk) continue;   // 只是这次清单没解析成功：保留旧版本继续跑（清单维度的影子校验）

                switch (slot.State)
                {
                    case PluginState.Active:
                        UnloadSlot(slot, "目录已移除");
                        break;
                    case PluginState.Disabled:
                    case PluginState.Failed:
                    case PluginState.Zombie:      // 墓碑对应的目录已经没了，展示也就没意义
                        RemoveSlot(slot);
                        break;
                }
            }

            RebuildCards();
            if (!quiet)
            {
                _log(LogLevel.Info, "插件",
                    $"已对账（{reason}）：运行 {ActiveCount} 个，共 {Slots.Count} 个插件条目");
                RaiseChanged();
            }
        }
    }

    private static bool SameFolder(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private PluginSlot? FindSlot(string id)
    {
        lock (_gate) return _slots.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private void AddSlot(PluginSlot slot)
    {
        lock (_gate) _slots.Add(slot);
    }

    /// <summary>清单坏了 / 目录名不对 / API 版本不兼容：留一个失败条目让用户看得见。</summary>
    private void UpsertBroken(string dir, string id, string error)
    {
        var slot = FindSlot(id);
        if (slot is not null && slot.State is PluginState.Active or PluginState.Staging) return;  // 旧版还在跑，别动
        if (slot is null)
        {
            slot = new PluginSlot { Manifest = new PluginManifest { Id = id, Name = id }, Folder = dir };
            AddSlot(slot);
        }
        bool changed = slot.State != PluginState.Failed || slot.LastError != error;
        slot.State = PluginState.Failed;
        slot.LastError = error;
        slot.Fingerprint = Fingerprint(dir);
        if (changed) _log(LogLevel.Error, "插件", $"{id} 无法加载：{error}");
    }

    // ================= 加载 / 重载 / 卸载 =================

    /// <summary>
    /// 加载一个新插件（UI 线程）。Init 期间槽位处于 Staging，卡片不会显示；
    /// Init 成功后才激活并发布卡片 —— 半途失败不会在界面上留下半张卡。
    /// </summary>
    private PluginSlot? LoadOne(string dir, PluginManifest m)
    {
        var slot = Prepare(dir, m);
        if (slot is null) return null;

        try
        {
            slot.Instance!.Init(new PluginInitContext(this, slot, _host), slot.Store!);
        }
        catch (Exception ex)
        {
            _log(LogLevel.Error, "插件", $"{m.DisplayName} 初始化失败（已回滚）：{Unwrap(ex).Message}");
            DiscardStaged(slot, "初始化失败");
            var failed = new PluginSlot
            {
                Manifest = m, Folder = dir, State = PluginState.Failed,
                LastError = Unwrap(ex).Message, Fingerprint = Fingerprint(dir),
            };
            AddSlot(failed);
            RebuildCards();
            RaiseChanged();
            return null;
        }

        Activate(slot);
        var extra = string.IsNullOrEmpty(m.Description) ? "" : $"（{m.Description}）";
        _log(LogLevel.Info, "插件", $"{m.DisplayName} 就绪{extra} · 第 {slot.Generation} 代");
        return slot;
    }

    /// <summary>
    /// 只做「程序集加载 + 类型解析 + 实例化」，不调 Init。
    /// 这是影子校验的第一阶段：新 dll 连类型都认不出来，就不该动旧版本。
    /// </summary>
    private PluginSlot? Prepare(string dir, PluginManifest m, bool registerFailure = true)
    {
        var dll = Path.Combine(dir, m.AssemblyFile);
        var gen = ++_generationSeq;
        PluginLoadContext? alc = null;
        var slot = new PluginSlot
        {
            Manifest = m, Folder = dir, Generation = gen, State = PluginState.Staging,
        };

        try
        {
            if (!File.Exists(dll))
                throw new FileNotFoundException($"找不到插件程序集 {m.AssemblyFile}");

            EnsureSharedRuntime(dir);
            alc = new PluginLoadContext(m.Id, gen, dll);
            var asm = alc.LoadFromFile(dll);
            var type = ResolveEntryType(asm, m);
            if (type is null)
                throw new InvalidOperationException("找不到 ILolPlugin 实现（检查 plugin.json 的 entry）");

            var inst = Activator.CreateInstance(type) as ILolPlugin
                       ?? throw new InvalidOperationException("插件类型无法实例化（需要 public 无参构造）");

            slot.Alc = alc;
            slot.PluginAssembly = asm;
            slot.Instance = inst;
            slot.Store = new PluginSettingsStore(Path.Combine(dir, "settings.json"), m.Settings);
            slot.Fingerprint = Fingerprint(dir);
            return slot;
        }
        catch (Exception ex)
        {
            var msg = Unwrap(ex).Message;
            _log(LogLevel.Error, "插件", $"{m.DisplayName} 加载失败：{msg}");
            try { alc?.Unload(); } catch { }
            if (registerFailure)
            {
                var failed = new PluginSlot
                {
                    Manifest = m, Folder = dir, State = PluginState.Failed,
                    LastError = msg, Fingerprint = Fingerprint(dir),
                };
                AddSlot(failed);
                RebuildCards();
                RaiseChanged();
            }
            return null;
        }
    }

    /// <summary>影子校验通过后正式接管：状态置 Active、加入集合、按需 Start。</summary>
    private void Activate(PluginSlot slot)
    {
        slot.State = PluginState.Active;
        slot.LoadedAt = DateTime.Now;
        AddSlot(slot);
        RebuildCards();
        if (_allStarted) SafeStart(slot);
        RaiseChanged();
    }

    private void SafeStart(PluginSlot slot)
    {
        try { slot.Instance?.Start(); }
        catch (Exception ex)
        {
            _log(LogLevel.Error, "插件", $"{slot.Name} 启动失败：{Unwrap(ex).Message}");
            slot.LastError = Unwrap(ex).Message;
        }
    }

    /// <summary>
    /// 重载：先在**新 ALC** 里完成加载 + Init，成功后才卸旧代；
    /// 任一步失败都保留旧版本继续跑（热更新的兜底）。
    /// </summary>
    public bool Reload(string id, string reason = "手动重载")
    {
        var slot = FindSlot(id);
        if (slot is null)
        {
            _log(LogLevel.Warn, "插件", $"{id} 不在已发现列表里，改为重新扫描");
            Reconcile(reason);
            return FindSlot(id) is { State: PluginState.Active };
        }
        if (slot.State is PluginState.Disabled)
        {
            _log(LogLevel.Warn, "插件", $"{slot.Name} 已停用，先从插件管理里启用再重载");
            return false;
        }
        if (slot.State is PluginState.Failed)
        {
            // 失败条目没有可停的实例：清掉它，让对账按当前磁盘内容重新加载一次
            RemoveSlot(slot);
            Reconcile(reason);
            return FindSlot(id) is { State: PluginState.Active };
        }

        // 手动重载 = 用户明确要再试一次：解开自动重载刹车。
        slot.AutoReloadSuspended = false;
        slot.ReloadTimes.Clear();
        return ReloadSlot(slot, reason);
    }

    private bool ReloadSlot(PluginSlot old, string reason)
    {
        if (old.State != PluginState.Active) return false;

        PluginManifest m;
        try { m = ManifestJson.Read(Path.Combine(old.Folder, "plugin.json")) ?? old.Manifest; }
        catch { m = old.Manifest; }

        _log(LogLevel.Info, "插件", $"{old.Name} 开始重载（{reason}）");

        var cand = Prepare(old.Folder, m, registerFailure: false);
        if (cand is null)
        {
            // 记住「这次失败对应的磁盘状态」：否则同一份坏文件会在每次对账时
            // 反复重建 ALC、刷同一条错误日志（2026-11-25 审查发现的重试风暴）。
            old.Fingerprint = Fingerprint(old.Folder);
            _log(LogLevel.Warn, "插件", $"{old.Name} 新版本校验失败，继续运行旧版本（当前第 {old.Generation} 代）");
            return false;
        }

        try
        {
            cand.Instance!.Init(new PluginInitContext(this, cand, _host), cand.Store!);
        }
        catch (Exception ex)
        {
            _log(LogLevel.Warn, "插件",
                $"{old.Name} 新版本初始化失败，继续运行旧版本：{Unwrap(ex).Message}");
            DiscardStaged(cand, "新版本初始化失败");
            old.Fingerprint = Fingerprint(old.Folder);
            return false;
        }

        // 提交：先停旧代（释放窗口/线程/卡片），再把候选转正
        UnloadSlot(old, reason + "：替换旧版本", raiseChanged: false, verify: true);

        cand.State = PluginState.Active;
        cand.LoadedAt = DateTime.Now;
        AddSlot(cand);
        RebuildCards();
        if (_allStarted) SafeStart(cand);
        _log(LogLevel.Info, "插件", $"{cand.Name} 重载完成 · 第 {cand.Generation} 代");
        RaiseChanged();
        RaisePluginsChanged();
        return true;
    }

    /// <summary>丢弃一个还没转正的候选（Init 失败/校验失败）：卡片、实例、ALC 一并清掉。</summary>
    private void DiscardStaged(PluginSlot slot, string why)
    {
        try { slot.Instance?.Stop(); } catch { }
        CardAdapter[] cards;
        lock (_gate) { cards = slot.Cards.ToArray(); slot.Cards.Clear(); }
        foreach (var c in cards) c.Detach();
        var alc = slot.Alc;
        slot.DropAssemblyReferences();
        slot.State = PluginState.Failed;
        slot.LastError = why;
        try { alc?.Unload(); } catch { }
    }

    /// <summary>
    /// 卸载一代插件。顺序不能乱：
    ///   ① Stop（插件自己收尾）→ ② 宿主兜底关它的窗口 → ③ 摘卡片 → ④ 断所有引用 → ⑤ Unload → ⑥ GC 校验。
    ///
    /// Stop 仍在**调用方线程（UI 线程）**执行 —— 插件要在 Stop 里关自己的窗口，
    /// 换线程会抛跨线程异常；代价是插件卡住时界面一起冻住。为了这种情况下仍能定位，
    /// 这里挂一个后台看门狗：超过 500ms 未返回就往日志和 stop-hang.log 落盘。
    /// </summary>
    private void UnloadSlot(PluginSlot slot, string reason, bool raiseChanged = true, bool verify = true)
    {
        var swTotal = Stopwatch.StartNew();
        slot.State = PluginState.Unloading;

        var swStop = Stopwatch.StartNew();
        using (StopWatchdog.Begin(slot, _log))
        {
            try { slot.Instance?.Stop(); }
            catch (Exception ex) { _log(LogLevel.Warn, "插件", $"{slot.Name} Stop 异常：{ex}"); }
        }
        slot.StopMs = (int)swStop.ElapsedMilliseconds;

        var swWin = Stopwatch.StartNew();
        ClosePluginWindows(slot);
        slot.WindowsMs = (int)swWin.ElapsedMilliseconds;

        var swCards = Stopwatch.StartNew();
        CardAdapter[] cards;
        lock (_gate) { cards = slot.Cards.ToArray(); slot.Cards.Clear(); }
        foreach (var c in cards) c.Detach();
        slot.CardsMs = (int)swCards.ElapsedMilliseconds;

        RemoveSlot(slot);

        var alc = slot.Alc;
        var wr = alc is null ? null : new WeakReference(alc, trackResurrection: false);
        lock (_gate) slot.DropAssemblyReferences();

        if (alc is not null)
        {
            try { alc.Unload(); }
            catch (Exception ex) { _log(LogLevel.Warn, "插件", $"{slot.Id} 程序集卸载请求失败：{ex.Message}"); }
        }

        RebuildCards();
        if (raiseChanged) RaiseChanged();
        RaisePluginsChanged();

        int total = (int)swTotal.ElapsedMilliseconds;
        if (total > 500)
            _log(LogLevel.Warn, "插件",
                $"{slot.Name} 卸载收尾用了 {total} ms（Stop {slot.StopMs} / 关窗 {slot.WindowsMs} / 摘卡 {slot.CardsMs}）；" +
                "规范要求 ≤500ms，检查是否在等网络/长任务/线程 Join");

        if (verify && wr is not null)
            _ = VerifyUnloadAsync(slot.Id, slot.Name, slot.Generation, slot.StopMs, total, wr, reason);

        _log(LogLevel.Info, "插件",
            $"{slot.Name} 已卸载（{reason}，第 {slot.Generation} 代，收尾 {total} ms）");
    }

    private void RemoveSlot(PluginSlot slot)
    {
        lock (_gate) _slots.Remove(slot);
    }

    /// <summary>
    /// 兜底关闭插件自己 new 出来的窗口。
    /// 插件规范要求 Stop 里自己关，但第三方插件经常忘 —— 窗口挂在 Application.OpenForms 上
    /// 会直接把插件程序集钉死，所以宿主替它关，并记一行日志（提醒作者改）。
    /// </summary>
    private void ClosePluginWindows(PluginSlot slot)
    {
        var asm = slot.PluginAssembly;
        var alcName = slot.Alc?.Name;
        if (asm is null) return;
        try
        {
            int open = 0, matched = 0;
            foreach (var form in Application.OpenForms.Cast<Form>().ToArray())
            {
                open++;
                // 判定归属：窗口类型所在的程序集就是插件程序集，或它所在的 ALC 就是本插件这一代。
                // （插件必须用自己定义的 Form 子类；直接 new Form 的类型属于 WinForms，无法归属。）
                var formAsm = form.GetType().Assembly;
                var formAlc = AssemblyLoadContext.GetLoadContext(formAsm);
                bool mine = formAsm == asm || (alcName is not null && formAlc?.Name == alcName);
                if (!mine) continue;

                matched++;
                try
                {
                    form.Close();
                    form.Dispose();
                }
                catch { }
            }
            if (matched > 0)
                _log(LogLevel.Warn, "插件",
                    $"{slot.Name} 卸载时还有 {matched} 个窗口没关，宿主已代为关闭（插件应在 Stop 里自己关）");
            else
                _log(LogLevel.Info, "插件",
                    $"{slot.Name} 卸载：没有发现本插件的窗口（当前共 {open} 个窗体）");
        }
        catch { /* 枚举窗体失败不影响卸载 */ }
    }

    /// <summary>
    /// 卸载后校验程序集是否真的被回收。
    /// 回收不掉通常只有三种原因：还有线程在跑插件代码、还有窗口开着、静态字段挂着宿主事件。
    /// 这里不强行处理，只把结论写进日志和插件管理界面（僵尸状态），让作者去查。
    /// </summary>
    private async Task VerifyUnloadAsync(string id, string name, int generation, int stopMs, int totalMs,
                                        WeakReference weak, string reason)
    {
        await Task.Yield();
        // 12 × 100ms：正常插件 1~2 轮就回收了，这里留足余量但别把界面拖住
        //（原来 20 轮 × 2 次阻塞式 Gen2 GC，9 个插件连续重载会明显卡顿）。
        for (int i = 0; i < 12 && weak.IsAlive; i++)
        {
            await Task.Delay(100);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        if (weak.IsAlive)
        {
            _log(LogLevel.Warn, "插件",
                $"{id} 第 {generation} 代已卸载（{reason}），但程序集未被回收 —— " +
                "检查插件是否还有后台线程/未关闭窗口/静态事件订阅（内存会保留到退出）");

            // 留一块「墓碑」在插件管理里：用户能看见哪一代没回收，方便让插件作者去修。
            // 它不参与加载判断（Reconcile 遇到 Zombie 会先清掉再装新版本）。
            var existing = FindSlot(id);
            if (existing is null)
            {
                var folder = Path.Combine(_root, id);
                AddSlot(new PluginSlot
                {
                    Manifest = new PluginManifest { Id = id, Name = name },
                    Folder = Directory.Exists(folder) ? folder : "",
                    Generation = generation,
                    State = PluginState.Zombie,
                    LastError = "程序集未被回收（可能有后台线程/窗口/静态引用）",
                });
            }
        }
        else
        {
            _log(LogLevel.Info, "插件", $"{id} 第 {generation} 代程序集已回收");
        }

        lock (_gate)
        {
            _unloadAudits.Add(new UnloadAudit
            {
                Id = id, Name = name, Generation = generation, StopMs = stopMs, TotalMs = totalMs,
                Collected = !weak.IsAlive, Reason = reason,
            });
            if (_unloadAudits.Count > 200) _unloadAudits.RemoveRange(0, _unloadAudits.Count - 200);
        }
        Post(RaiseChanged);
    }

    // ================= 卡片 =================

    /// <summary>
    /// 注册一张卡（只允许在 Init 期间、UI 线程调用）。
    /// 返回 null 的三种情况都会写日志：插件已卸载/失败、后台线程调用、重复注册。
    /// </summary>
    internal CardAdapter? RegisterCard(PluginSlot slot, string title, string desc, bool showAuto)
    {
        if (!IsSlotAlive(slot))
        {
            _log(LogLevel.Warn, "插件", $"{slot.Name} 在卸载之后仍尝试注册卡片，已忽略");
            return null;
        }

        // 卡片是 WinForms 控件：必须在 UI 线程创建，否则后续 Controls.Add 会跨线程崩。
        // 插件规范要求「只在 Init 里注册」，Init 一定在 UI 线程 → 这里只做防御。
        if (_uiCtx is not null && SynchronizationContext.Current != _uiCtx)
        {
            _log(LogLevel.Warn, "插件", $"{slot.Name} 在后台线程注册卡片被拒绝（卡片只能在 Init / UI 线程注册）");
            return null;
        }

        CardAdapter adapter;
        lock (_gate)
        {
            if (slot.Cards.Count > 0)
            {
                // 契约写的是「同一插件重复注册会被拒绝」；界面也按插件 id 只摆一张卡，
                // 放行第二张只会得到一个永远不显示的控件。
                _log(LogLevel.Warn, "插件", $"{slot.Name} 重复注册卡片被拒绝（一个插件只支持一张卡）");
                return null;
            }

            var card = new ActionCard
            {
                CardTitle = title,
                CardDesc = desc,
                Accent = T.BarGold,
                ShowAuto = showAuto,
                Dock = DockStyle.Top,
                Height = T.CardH,
                Margin = new Padding(0, 0, 0, 4),
            };
            adapter = new CardAdapter(card, slot.Manifest.Order, slot.Id, slot.Name);
            adapter.Wire();
            slot.Cards.Add(adapter);
        }

        if (slot.State == PluginState.Active) { RebuildCards(); RaiseChanged(); }
        return adapter;
    }

    private void RebuildCards()
    {
        lock (_gate)
        {
            _cards = _slots
                .Where(s => s.State == PluginState.Active)
                .SelectMany(s => s.Cards)
                .OrderBy(c => c.Order)
                .ToArray();
        }
    }

    // ================= 事件登记（按插件归属） =================

    /// <summary>槽位是否还活着（初始化中，或已激活且在集合里）。在锁内判断。</summary>
    private bool AliveNoLock(PluginSlot slot) =>
        slot.State == PluginState.Staging ||
        (slot.State == PluginState.Active && _slots.Contains(slot));

    /// <summary>给 PluginInitContext 用：插件卸载后（后台线程还活着）的注册一律拒绝。</summary>
    internal bool IsSlotAlive(PluginSlot slot)
    {
        lock (_gate) return AliveNoLock(slot);
    }

    internal void AddPhaseHandler(PluginSlot slot, Action<string> h)
    {
        lock (_gate) { if (AliveNoLock(slot)) slot.PhaseHandlers.Add(h); }
    }

    internal void AddTickHandler(PluginSlot slot, Action<ClientSnapshot> h)
    {
        lock (_gate) { if (AliveNoLock(slot)) slot.TickHandlers.Add(h); }
    }

    internal void AddEventHandler(PluginSlot slot, string uri, Action<PluginEvent> h)
    {
        lock (_gate) { if (AliveNoLock(slot)) slot.EventHandlers.Add((uri, h)); }
    }

    internal void AddPluginsChangedHandler(PluginSlot slot, Action h)
    {
        lock (_gate) { if (AliveNoLock(slot)) slot.ChangedHandlers.Add(h); }
    }

    internal void RemovePluginsChangedHandler(PluginSlot slot, Action h)
    {
        lock (_gate) slot.ChangedHandlers.Remove(h);
    }

    // ================= 扇出 =================

    public void FirePhase(string phase)
    {
        var snap = Snapshot(s => s.PhaseHandlers.Select(h => (Slot: s, Call: (Action)(() => h(phase)))));
        InvokeAll(snap, "阶段回调");
    }

    public void FireTick(ClientSnapshot cs)
    {
        var snap = Snapshot(s => s.TickHandlers.Select(h => (Slot: s, Call: (Action)(() => h(cs)))));
        InvokeAll(snap, "tick 回调");
    }

    public void FireEvent(PluginEvent ev)
    {
        var snap = Snapshot(s => s.EventHandlers
            .Where(x => string.Equals(x.Uri, ev.Uri, StringComparison.OrdinalIgnoreCase))
            .Select(x => (Slot: s, Call: (Action)(() => x.Handler(ev)))));
        InvokeAll(snap, $"事件回调（{ev.Uri}）");
    }

    private (PluginSlot Slot, Action Call)[] Snapshot(
        Func<PluginSlot, IEnumerable<(PluginSlot Slot, Action Call)>> select)
    {
        lock (_gate)
        {
            return _slots.Where(s => s.State == PluginState.Active)
                         .SelectMany(select)
                         .ToArray();
        }
    }

    private void InvokeAll((PluginSlot Slot, Action Call)[] snap, string what)
    {
        foreach (var (slot, call) in snap)
        {
            if (slot.State != PluginState.Active) continue;   // 快照生成后可能已被卸载
            try { call(); }
            catch (Exception ex)
            {
                _log(LogLevel.Error, "插件", $"{slot.Name} {what}异常：{Unwrap(ex).Message}");
            }
        }
    }

    /// <summary>通知插件「插件集合变了」（后台线程，避免插件里的耗时操作卡住 UI）。</summary>
    private void RaisePluginsChanged()
    {
        (PluginSlot Slot, Action Handler)[] handlers;
        lock (_gate)
        {
            handlers = _slots.Where(s => s.State == PluginState.Active)
                             .SelectMany(s => s.ChangedHandlers.Select(h => (Slot: s, Handler: h)))
                             .ToArray();
        }
        if (handlers.Length == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var (slot, h) in handlers)
            {
                // 快照之后插件可能已经被卸载：再执行它的委托就是「卸载后仍有插件代码在跑」，
                // 既破坏回收前提，也会把旧 ALC 多钉住一会儿。
                if (slot.State != PluginState.Active) continue;
                try { h(); } catch (Exception ex) { _log(LogLevel.Warn, "插件", "PluginsChanged 回调异常：" + ex); }
            }
        });
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { _log(LogLevel.Error, "插件", "界面刷新回调异常：" + ex.Message); }
    }

    // ================= 服务发现（跨插件） =================

    /// <summary>
    /// 按接口找服务，返回的是**代理**而不是插件实例本身。
    ///
    /// 为什么必须代理：使用方插件（如 deathwatch）会把返回值存进自己的字段。
    /// 如果直接给实例，提供方（watchvideo）重载后旧实例仍被握着 →
    /// 旧程序集永远回收不掉，而且调用一直打到旧代码上。
    /// 代理每次调用实时解析当前 Active 的提供者，重载后自动切到新一代。
    ///
    /// 限制（写进规范）：服务接口必须是 interface，只放方法和属性，不要放事件/依赖引用相等。
    /// </summary>
    public T? FindService<T>() where T : class
    {
        // 传 class 进来没法做代理：使用方一存字段就把提供方实例（和它的 ALC）钉死了，
        // 热重载后还会继续打到旧代码。这类误用必须早暴露，不能静默返回实例。
        if (!typeof(T).IsInterface)
            throw new InvalidOperationException(
                $"跨插件服务接口必须是 interface（收到的是 {typeof(T).FullName}）。" +
                "请把能力声明成 Contracts 里的接口，提供方实现它，使用方用 GetService<Ixxx>() 取代理。");

        lock (_gate)
        {
            if (!_slots.Any(s => s.State == PluginState.Active && s.Instance is T)) return null;
        }

        var proxy = DispatchProxy.Create<T, ServiceProxy<T>>();
        ((ServiceProxy<T>)(object)proxy).Resolve = () =>
        {
            lock (_gate) return _slots.FirstOrDefault(s => s.State == PluginState.Active && s.Instance is T)?.Instance as T;
        };
        return proxy;
    }

    // ================= 设置 / 信息 =================

    /// <summary>
    /// 全部已知插件（含停用/失败），给设置窗的「功能 · 启用/关闭」列表用。
    /// 不能用 PluginSections（只有 Active 的）——否则全关掉后再也找不到重新打开的入口。
    /// </summary>
    public List<(string Id, string Name)> KnownPlugins
    {
        get
        {
            lock (_gate)
            {
                return _slots
                    .Where(s => s.State is PluginState.Active or PluginState.Disabled or PluginState.Failed)
                    .OrderBy(s => s.Manifest.Order)
                    .Select(s => (s.Id, s.Name))
                    .ToList();
            }
        }
    }

    /// <summary>按卡片顺序导出各插件的设置分区，供宿主设置窗渲染（只含 Active 插件）。</summary>
    public List<PluginSettingsSection> PluginSections()
    {
        lock (_gate)
        {
            return _slots
                .Where(s => s.State == PluginState.Active && s.Store is not null)
                .OrderBy(s => s.Manifest.Order)
                .Select(s => new PluginSettingsSection
                {
                    PluginId = s.Manifest.Id,
                    PluginName = s.Manifest.DisplayName,
                    Store = s.Store!,
                    Schemas = s.Manifest.Settings,
                })
                .ToList();
        }
    }

    public void NotifySettingsChanged()
    {
        foreach (var slot in Slots.Where(s => s.State == PluginState.Active))
        {
            if (slot.Instance is not ISettingsChangedAware aware) continue;
            try { aware.OnSettingsChanged(); }
            catch (Exception ex) { _log(LogLevel.Error, "插件", $"{slot.Name} 同步设置失败：{ex.Message}"); }
        }
    }

    public void NotifySelfTest()
    {
        foreach (var slot in Slots.Where(s => s.State == PluginState.Active))
        {
            if (slot.Instance is not ISelfTestAware st) continue;
            try { st.OnSelfTest(); } catch { }
        }
    }

    /// <summary>插件的目录（右键「查看说明」从这里读 说明.md）。</summary>
    public string? PluginFolder(string pluginId) =>
        FindSlot(pluginId)?.Folder ?? Path.Combine(_root, pluginId);

    /// <summary>用户在设置里启停功能：只改内存集合，持久化由宿主设置窗负责。</summary>
    public void SetDisabled(IEnumerable<string> ids, string reason = "设置变更")
    {
        var next = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        // 刚被重新启用的 id：如果之前是「加载失败」，清掉失败条目让对账重新尝试一次
        // （否则指纹没变就永远卡在 Failed，用户点「启用」看起来没反应）。
        foreach (var id in _disabled.Where(x => !next.Contains(x)).ToArray())
        {
            var s = FindSlot(id);
            if (s is { State: PluginState.Failed or PluginState.Zombie }) RemoveSlot(s);
        }
        _disabled = next;
        Reconcile(reason);
    }

    /// <summary>
    /// 设置窗「功能 · 启用 / 关闭」的数据源：包含运行中、已停用、加载失败的插件。
    /// 必须包含停用的 —— 否则把所有功能都关掉后，设置窗里就再也找不到打开它们的入口了。
    /// </summary>
    public bool IsDisabledByUser(string id) => _disabled.Contains(id);

    // ================= 共享运行时 =================

    /// <summary>
    /// 预载插件共享的 WinRT 运行时（Microsoft.Windows.SDK.NET.dll / WinRT.Runtime.dll）。
    ///
    /// 为什么必须有：多个插件都可能带这两个 dll（各自目录一份）。它们内部注册
    /// 进程级全局单例（ComWrappers），**加载两份时第二份初始化会直接抛
    /// 「Attempt to update previously set global instance」**（2026-10-25 实测）。
    /// 处理思路和 Contracts 一样：先找一份进默认上下文，各插件 ALC 的解析规则
    /// 看到默认上下文里已经有了就复用那一份，永远只有一份真正初始化。
    ///
    /// 热插拔补充：运行中新装一个带 WinRT 的插件时也要补这一步，
    /// 否则它会在自己的 ALC 里加载第二份 → 一调 OCR 就炸。
    /// </summary>
    /// <summary>
    /// 共享运行时的本地缓存目录。
    /// 不能直接从插件目录 LoadFrom：那会锁住插件目录里的 dll，用户运行中删/换插件目录
    /// 就会报「文件被占用」（2026-11-25 子 agent 验收实测）。复制到用户缓存再加载，
    /// 插件目录就随时可删可换。
    /// </summary>
    private static readonly string SharedRuntimeCache = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LOLToolbox", "shared-runtime");

    private void PreloadSharedRuntime(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var name in new[] { "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll" })
        {
            if (DefaultHas(name)) continue;
            try
            {
                var found = Directory.GetFiles(root, name, SearchOption.AllDirectories).FirstOrDefault();
                if (found is null) continue;
                LoadSharedRuntime(found, name, "已预载");
            }
            catch (Exception ex)
            {
                _log(LogLevel.Warn, "插件", $"共享运行时 {name} 预载失败：{ex.Message}");
            }
        }
    }

    private void EnsureSharedRuntime(string pluginDir)
    {
        foreach (var name in new[] { "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll" })
        {
            if (DefaultHas(name)) continue;
            var p = Path.Combine(pluginDir, name);
            if (!File.Exists(p)) continue;
            try
            {
                LoadSharedRuntime(p, name, $"已按需预载（{Path.GetFileName(pluginDir)}）");
            }
            catch (Exception ex)
            {
                _log(LogLevel.Warn, "插件", $"共享运行时 {name} 预载失败：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 从缓存副本加载共享运行时（默认上下文）。
    /// 同一个文件内容只缓存一份（按 SHA256 前 16 位分目录），换版本会落到新目录，
    /// 不会因为旧文件被锁而失败。
    /// </summary>
    private void LoadSharedRuntime(string source, string fileName, string what)
    {
        string loadPath = source;
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)))[..16];
            var dir = Path.Combine(SharedRuntimeCache, hash);
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, fileName);
            if (!File.Exists(dest)) File.Copy(source, dest, overwrite: true);
            loadPath = dest;
        }
        catch (Exception ex)
        {
            // 复制失败（磁盘满/权限）就退回原路径：还能用，只是插件目录会被锁
            _log(LogLevel.Warn, "插件", $"共享运行时 {fileName} 缓存失败，改从插件目录加载：{ex.Message}");
            loadPath = source;
        }

        Assembly.LoadFrom(loadPath);
        _log(LogLevel.Info, "插件", $"共享运行时 {fileName} {what}（默认上下文）");
    }

    private static bool DefaultHas(string fileName)
    {
        var shortName = Path.GetFileNameWithoutExtension(fileName);
        return System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies
            .Any(a => string.Equals(a.GetName().Name, shortName, StringComparison.OrdinalIgnoreCase));
    }

    // ================= 工具 =================

    private static Type? ResolveEntryType(Assembly asm, PluginManifest m)
    {
        Type? type = null;
        if (!string.IsNullOrWhiteSpace(m.Entry))
        {
            var typeName = m.Entry.Split(',')[0].Trim();
            type = asm.GetType(typeName, throwOnError: false);
        }

        if (type is not null) return type;

        Type?[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types; }

        return types.FirstOrDefault(t =>
            t is { IsAbstract: false, IsInterface: false } && typeof(ILolPlugin).IsAssignableFrom(t));
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;

    /// <summary>
    /// 文件指纹：插件清单 + 所有 dll / deps.json 的相对路径、大小、修改时间。
    /// 只用来判断「有没有变」，不需要跨进程稳定，取 SHA256 前 16 位即可。
    /// settings.json / pdb / 说明.md 不参与（写设置、改文档不该触发重载）。
    /// </summary>
    private static string Fingerprint(string dir)
    {
        try
        {
            var sb = new StringBuilder();
            var files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var rel = Path.GetRelativePath(dir, f);
                    if (rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return false;
                    var name = Path.GetFileName(f);
                    if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) return false;
                    return name.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)
                           || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                           || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (var f in files)
            {
                var fi = new FileInfo(f);
                sb.Append(Path.GetRelativePath(dir, f)).Append('|')
                  .Append(fi.Length).Append('|')
                  .Append(fi.LastWriteTimeUtc.Ticks).Append(';');
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash)[..16];
        }
        catch
        {
            return "unreadable";
        }
    }
}

/// <summary>
/// 服务代理：宿主返回给插件的是它，而不是提供方插件的真实实例。
/// 每次调用实时查「当前 Active 的提供者」，所以提供方热重载后使用方自动用上新代码，
/// 旧代际也不会因为被使用方字段引用而无法回收。
/// </summary>
public class ServiceProxy<T> : DispatchProxy where T : class
{
    internal Func<T?> Resolve = () => null;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var target = Resolve();
        var ret = targetMethod?.ReturnType ?? typeof(void);

        if (target is null)
        {
            if (ret == typeof(void)) return null;
            if (ret == typeof(Task)) return Task.CompletedTask;
            if (ret.IsGenericType && ret.GetGenericTypeDefinition() == typeof(Task<>))
            {
                // 提供方不在时给一个「已完成、结果为默认值」的 Task：
                // 否则 await svc.XxxAsync() 会直接 NRE，插件作者根本没法按规范写 try/catch。
                var inner = ret.GetGenericArguments()[0];
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
                return fromResult.Invoke(null, new[] { inner.IsValueType ? Activator.CreateInstance(inner) : null });
            }
            return ret.IsValueType ? Activator.CreateInstance(ret) : null;   // ValueTask 的 default 即「已完成」
        }

        try
        {
            return targetMethod!.Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;   // 不可达，编译器需要
        }
    }
}

/// <summary>
/// Stop 看门狗：Stop() 在 UI 线程同步执行，插件要是卡在里面，整个界面就冻住了，
/// 而且「Stop 超时」的告警永远等不到（代码走不到那一行）。
///
/// 这里另起一个后台线程盯着耗时：超过阈值先写日志（日志落盘是同步的，不依赖 UI 消息循环），
/// 再追加一行到 %LOCALAPPDATA%\LOLToolbox\stop-hang.log。
/// 界面回不来了也能事后知道是哪个插件、第几代卡住的 —— 不承诺强杀，只承诺能定位。
/// </summary>
internal sealed class StopWatchdog : IDisposable
{
    private static readonly int[] Marks = { 500, 2000, 5000, 15000 };

    private volatile bool _finished;
    private readonly Thread _thread;

    private StopWatchdog(PluginSlot slot, Action<LogLevel, string, string> log)
    {
        _thread = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            foreach (var mark in Marks)
            {
                while (!_finished)
                {
                    int remain = mark - (int)sw.ElapsedMilliseconds;
                    if (remain <= 0) break;
                    Thread.Sleep(Math.Min(remain, 50));
                }
                if (_finished) return;

                long ms = sw.ElapsedMilliseconds;
                try { log(LogLevel.Warn, "插件", $"{slot.Name} 的 Stop 已阻塞 {ms} ms（界面此时无响应），详见 stop-hang.log"); }
                catch { }
                try
                {
                    var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "LOLToolbox");
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "stop-hang.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {slot.Id} 第 {slot.Generation} 代 Stop 阻塞 {ms} ms" +
                        Environment.NewLine);
                }
                catch { }
            }
        })
        { IsBackground = true, Name = "plugin-stop-watchdog" };
    }

    public static StopWatchdog Begin(PluginSlot slot, Action<LogLevel, string, string> log)
    {
        var w = new StopWatchdog(slot, log);
        w._thread.Start();
        return w;
    }

    public void Dispose()
    {
        _finished = true;
        try { _thread.Join(100); } catch { }
    }
}
