using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PopupGuardPlugin;

/// <summary>
/// 「弹窗守护」用到的 Win32 全部集中在这里。
///
/// 为什么自己再写一份：插件是纯 net9.0 类库（不引 WinForms，拿不到 Screen/Form），
/// 而项目里其它插件的 Win32 帮助类都是各自 internal 的 —— 插件之间独立 ALC，
/// 互相看不见类型，只能照着 WatchVideoPlugin/Win32.cs 的写法重新声明。
///
/// 相比现有帮助类，本文件新增了三块全项目原本没有的能力：
///   ① 显示器枚举 + 主副屏判定（EnumDisplayMonitors / GetMonitorInfo）
///   ② 矩形相交（游戏窗口 vs 覆盖窗口）
///   ③ WinEvent 钩子（窗口一出现就立刻唤醒扫描，不必等轮询）
/// </summary>
internal static class Win32
{
    // ---- 窗口动作 / 样式 ----
    public const int SW_MINIMIZE = 6;
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;

    // ---- 显示器 ----
    public const uint MONITORINFOF_PRIMARY = 0x00000001;

    // ---- 消息循环 ----
    public const uint QS_ALLINPUT = 0x04FF;
    public const uint PM_REMOVE = 0x0001;
    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 258;
    public const uint WAIT_FAILED = 0xFFFFFFFF;

    // ---- WinEvent ----
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_CREATE = 0x8000;   // 0x8000..0x8004 连续一段，
    public const uint EVENT_OBJECT_REORDER = 0x8004;  // 含 SHOW / HIDE / Z 序变化
    public const uint EVENT_OBJECT_CLOAKED = 0x8017;
    public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    public readonly struct Display
    {
        public readonly RECT Bounds;
        public readonly bool IsPrimary;
        public Display(RECT bounds, bool isPrimary) { Bounds = bounds; IsPrimary = isPrimary; }
    }

    /// <summary>一次 Inspect 的结果。拿不到进程名时 Proc 为空串。</summary>
    public sealed class WindowInfo
    {
        public IntPtr Hwnd;
        public uint Pid;
        public string Proc = "";
        public string Title = "";
        public string Class = "";
        public RECT Rect;
        public long Style;
        public long ExStyle;
        public bool Iconic;
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    // lprcMonitor 用 IntPtr 而不是 ref RECT：本插件靠 GetMonitorInfo 取显示器信息，
    // 用不上这个回调参数；声明成 ref 会逼着调用方的 lambda 写 ref 修饰符（CS1676）。
    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);
    public delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", SetLastError = true)] public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder s, int nMaxCount);

    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")] public static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr pHandles,
        bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);
    [DllImport("user32.dll")] public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd,
        uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] public static extern IntPtr DispatchMessage(ref MSG lpMsg);

    // ================= 进程名缓存 =================

    private static readonly Dictionary<uint, (string Name, DateTime At)> ProcCache = new();
    private static readonly object ProcLock = new();

    /// <summary>
    /// 进程名小写。GetProcessById 会开句柄，每 150ms 对几十个窗口各调一次太浪费，
    /// 这里做 20 秒缓存（pid 在 20 秒内被复用并换成别的进程，概率可忽略）。
    /// </summary>
    public static string ProcessNameOf(uint pid)
    {
        lock (ProcLock)
        {
            if (ProcCache.TryGetValue(pid, out var e) && (DateTime.UtcNow - e.At).TotalSeconds < 20)
                return e.Name;
            string name = "";
            try { name = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); }
            catch { /* 进程刚退出，或者权限不够 */ }
            if (ProcCache.Count > 256) ProcCache.Clear();
            ProcCache[pid] = (name, DateTime.UtcNow);
            return name;
        }
    }

    // ================= 窗口枚举 =================

    /// <summary>
    /// EnumWindows 的顺序就是 Z 序（从最顶到底）。这里只做最便宜的过滤，
    /// 保留下来的相对顺序不变 —— 「排在游戏窗口前面」＝「盖在游戏上面」。
    /// </summary>
    public static List<IntPtr> ZOrderWindows()
    {
        var list = new List<IntPtr>();
        try
        {
            EnumWindows((h, _) =>
            {
                if (h == IntPtr.Zero) return true;
                if (!IsWindowVisible(h)) return true;
                if (IsIconic(h)) return true;      // 已经最小化的不用管
                list.Add(h);
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 枚举期间有窗口销毁，忽略即可 */ }
        return list;
    }

    public static WindowInfo? Inspect(IntPtr hwnd)
    {
        try
        {
            if (!IsWindow(hwnd)) return null;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!GetWindowRect(hwnd, out var rect)) return null;

            var titleSb = new StringBuilder(512);
            GetWindowText(hwnd, titleSb, titleSb.Capacity);
            var classSb = new StringBuilder(256);
            GetClassName(hwnd, classSb, classSb.Capacity);

            return new WindowInfo
            {
                Hwnd = hwnd,
                Pid = pid,
                Proc = ProcessNameOf(pid),
                Title = titleSb.ToString(),
                Class = classSb.ToString(),
                Rect = rect,
                Style = unchecked((uint)GetWindowLong(hwnd, GWL_STYLE)),
                ExStyle = unchecked((uint)GetWindowLong(hwnd, GWL_EXSTYLE)),
                Iconic = IsIconic(hwnd),
            };
        }
        catch { return null; }
    }

    /// <summary>复用已找到的对局句柄前先确认它还是游戏窗口（防止 hwnd 被复用）。</summary>
    public static bool IsGameWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return string.Equals(ProcessNameOf(pid), "league of legends", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>找对局窗口：进程名 league of legends，取面积最大的那个可见窗口。</summary>
    public static IntPtr FindGameWindow()
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;
        foreach (var h in ZOrderWindows())
        {
            try
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!string.Equals(ProcessNameOf(pid), "league of legends", StringComparison.Ordinal)) continue;
                if (!GetWindowRect(h, out var r)) continue;
                long area = (long)r.Width * r.Height;
                if (area > bestArea) { bestArea = area; best = h; }
            }
            catch { /* 单个窗口失败不影响整轮 */ }
        }
        return best;
    }

    // ================= 显示器 =================

    /// <summary>枚举所有显示器；主屏用 MONITORINFOF_PRIMARY 标记（主屏不一定在 0,0）。</summary>
    public static List<Display> Displays()
    {
        var list = new List<Display>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                    list.Add(new Display(mi.rcMonitor, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 拿不到就当作没有副屏，由调用方保守处理 */ }
        return list;
    }

    /// <summary>窗口中心点落在主屏内才返回 true；落在副屏或屏幕外一律 false。</summary>
    public static bool IsOnPrimary(RECT r, List<Display> displays)
    {
        if (displays.Count == 0) return true;   // 拿不到显示器信息时不误判，按单屏处理
        int cx = r.Left + r.Width / 2;
        int cy = r.Top + r.Height / 2;
        foreach (var d in displays)
        {
            var b = d.Bounds;
            if (cx >= b.Left && cx < b.Right && cy >= b.Top && cy < b.Bottom)
                return d.IsPrimary;
        }
        return false;
    }

    /// <summary>两个矩形有实际重叠（边界相接不算）。</summary>
    public static bool Overlaps(RECT a, RECT b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    // ================= 动作 =================

    /// <summary>
    /// 最小化窗口。ShowWindow 的返回值只表示「之前是否可见」，不代表动作成功，
    /// 所以必须复查 IsIconic —— 提权进程（UIPI）或不允许最小化的窗口会静默失败。
    /// </summary>
    public static bool Minimize(IntPtr hwnd)
    {
        try
        {
            ShowWindow(hwnd, SW_MINIMIZE);
            for (int i = 0; i < 6; i++)
            {
                if (IsIconic(hwnd)) return true;
                Thread.Sleep(10);
            }
            return IsIconic(hwnd);
        }
        catch { return false; }
    }
}
