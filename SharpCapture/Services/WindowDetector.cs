using System.Runtime.InteropServices;
using System.Text;

namespace SharpCapture.Services;

/// <summary>候选窗口信息（供悬停高亮、穿透切换、边缘吸附共用）</summary>
public sealed class WindowCandidate
{
    public IntPtr Hwnd { get; init; }
    public System.Drawing.Rectangle Bounds { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ClassName { get; init; } = string.Empty;
    /// <summary>菜单 / 工具浮窗等弹出式窗口</summary>
    public bool IsPopup { get; init; }
    /// <summary>挡路的小浮层、工具窗：默认排在后面，但仍可通过 Alt / 滚轮选中</summary>
    public bool LowPriority { get; init; }

    /// <summary>用于界面显示的友好名称</summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Title) ? Title.Trim() :
        IsPopup ? "弹出窗口" : "(无标题窗口)";
}

/// <summary>
/// 鼠标所在顶层窗口探测：用于截图时悬停高亮窗口、单击整窗选取、边缘吸附、穿透切换。
/// 思路：不调用 WindowFromPoint（会被全屏遮罩自己挡住），而是 EnumWindows 按 Z 序从顶到底
/// 收集所有包含该点、可见、非最小化、非本进程的窗口，再过滤系统辅助层并按「是否挡路」排序。
/// </summary>
public static class WindowDetector
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private static readonly HashSet<string> SkipClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "MultitaskingViewFrame", "ForegroundStaging",
        "XamlExplorerHostIslandWindow", "SysShadow",
        // 系统提示、输入法、手势边缘等辅助层，不应作为截图目标
        "tooltips_class32", "IME", "MSCTFIME UI", "CiceroUIWndFrame",
        "EdgeUiInputTopWndClass", "EdgeUiInputBtmWndClass"
    };

    /// <summary>获取虚拟桌面范围（物理像素，支持多显示器与负坐标）</summary>
    public static System.Drawing.Rectangle GetVirtualScreenBounds()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0)
            return System.Drawing.Rectangle.FromLTRB(0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));
        return System.Drawing.Rectangle.FromLTRB(x, y, x + w, y + h);
    }

    /// <summary>获取所有可作为截图目标的可见顶层窗口（已按 Z 序 + 智能优先级排序）</summary>
    public static List<WindowCandidate> GetVisibleWindows(System.Drawing.Rectangle? clipTo = null)
    {
        var virtualBounds = clipTo ?? GetVirtualScreenBounds();
        var ownPid = (uint)Environment.ProcessId;
        var normal = new List<WindowCandidate>();
        var low = new List<WindowCandidate>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == ownPid) return true;

            // DWM 合成隐藏（cloaked）窗口不可见，跳过
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var ex = GetWindowLong(hWnd, GWL_EXSTYLE);
            bool isTool = (ex & WS_EX_TOOLWINDOW) != 0;
            bool isLayered = (ex & WS_EX_LAYERED) != 0;
            bool isClickThrough = (ex & WS_EX_TRANSPARENT) != 0;

            var clsSb = new StringBuilder(128);
            int clsLen = GetClassName(hWnd, clsSb, clsSb.Capacity);
            var cls = clsLen > 0 ? clsSb.ToString() : string.Empty;
            if (SkipClasses.Contains(cls)) return true;

            // 透明 + 鼠标穿透的挂件/悬浮层：永远挡在真正想截的窗口前面，直接排除
            if (isClickThrough && isLayered) return true;

            var titleSb = new StringBuilder(512);
            int titleLen = GetWindowText(hWnd, titleSb, titleSb.Capacity);
            var title = titleLen > 0 ? titleSb.ToString().Trim() : string.Empty;

            RectOf(hWnd, out var raw);
            var r = System.Drawing.Rectangle.Intersect(raw, virtualBounds);
            if (r.Width < 24 || r.Height < 24) return true;

            bool isMenu = cls == "#32768";
            bool hasTitle = title.Length > 0;
            long area = (long)r.Width * r.Height;

            // 无标题的小窗口基本是 tooltip、气泡、候选词等辅助浮层；
            // 有标题的弹窗、面积够大的无标题应用窗（游戏/终端/UWP）则保留。
            if (!hasTitle && !isMenu)
            {
                if (area < 200L * 140) return true;
                if (isTool) return true;
            }

            // 置顶小挂件、无标题大浮层、工具浮窗：不算无效，但默认让位给后面的主窗口，
            // 用户仍可按 Alt / 滚轮穿透将其选中。
            bool lowPriority = !isMenu && (
                (isTool && area < 420L * 300) ||
                (!hasTitle && area < 420L * 300) ||
                (r.Width < 160 && r.Height < 100));

            var cand = new WindowCandidate
            {
                Hwnd = hWnd,
                Bounds = r,
                Title = title,
                ClassName = cls,
                IsPopup = isMenu || isTool,
                LowPriority = lowPriority
            };
            (lowPriority ? low : normal).Add(cand);
            return true;
        }, IntPtr.Zero);

        normal.AddRange(low);
        return normal;
    }

    /// <summary>按 Z 序查找屏幕物理坐标 (screenX, screenY) 命中的候选窗口列表（最该选的排在前面）</summary>
    public static List<WindowCandidate> GetCandidatesAt(int screenX, int screenY)
    {
        var result = new List<WindowCandidate>();
        foreach (var c in GetVisibleWindows())
        {
            var r = c.Bounds;
            if (screenX < r.Left || screenX >= r.Right || screenY < r.Top || screenY >= r.Bottom) continue;
            result.Add(c);
        }
        return result;
    }

    /// <summary>按 Z 序查找屏幕物理坐标 (screenX, screenY) 命中的顶层窗口矩形（物理像素）</summary>
    public static bool TryGetWindowAt(int screenX, int screenY, out System.Drawing.Rectangle bounds)
        => TryGetWindowAt(screenX, screenY, out bounds, out _);

    /// <summary>同上，同时返回命中的窗口候选</summary>
    public static bool TryGetWindowAt(int screenX, int screenY, out System.Drawing.Rectangle bounds, out WindowCandidate? candidate)
    {
        bounds = System.Drawing.Rectangle.Empty;
        candidate = GetCandidatesAt(screenX, screenY).FirstOrDefault();
        if (candidate == null) return false;
        bounds = candidate.Bounds;
        return true;
    }

    /// <summary>按 Z 序查找屏幕物理坐标 (screenX, screenY) 命中的顶层窗口句柄（滚动长截图定位目标窗口用）</summary>
    public static bool TryGetWindowHandleAt(int screenX, int screenY, out IntPtr hwnd)
    {
        var c = GetCandidatesAt(screenX, screenY).FirstOrDefault();
        hwnd = c?.Hwnd ?? IntPtr.Zero;
        return hwnd != IntPtr.Zero;
    }

    /// <summary>按句柄获取窗口矩形与标题（一键截取当前活动窗口用）</summary>
    public static bool TryGetWindowByHandle(IntPtr hwnd, out System.Drawing.Rectangle bounds, out string title)
    {
        bounds = System.Drawing.Rectangle.Empty;
        title = string.Empty;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        RectOf(hwnd, out var raw);
        var r = System.Drawing.Rectangle.Intersect(raw, GetVirtualScreenBounds());
        if (r.Width < 24 || r.Height < 24) return false;

        var sb = new StringBuilder(512);
        if (GetWindowText(hwnd, sb, sb.Capacity) > 0) title = sb.ToString().Trim();
        bounds = r;
        return true;
    }

    private static void RectOf(IntPtr hWnd, out System.Drawing.Rectangle r)
    {
        // 优先 DWM 扩展边框：去掉 Win10/11 窗口外侧不可见的阴影边框，选区贴边更准
        if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dr, Marshal.SizeOf<RECT>()) == 0)
        {
            r = System.Drawing.Rectangle.FromLTRB(dr.Left, dr.Top, dr.Right, dr.Bottom);
            return;
        }
        if (GetWindowRect(hWnd, out var wr))
        {
            r = System.Drawing.Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
            return;
        }
        r = System.Drawing.Rectangle.Empty;
    }
}
