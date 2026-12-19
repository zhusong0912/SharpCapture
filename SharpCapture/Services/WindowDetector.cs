using System.Runtime.InteropServices;
using System.Text;

namespace SharpCapture.Services;

/// <summary>
/// 鼠标所在顶层窗口探测：用于截图时悬停高亮窗口、单击整窗选取。
/// 思路：不调用 WindowFromPoint（会被全屏遮罩自己挡住），而是 EnumWindows 按 Z 序从顶到底
/// 找到第一个包含该点、可见、非最小化、有标题、非本进程、非桌面/任务栏的窗口。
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
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private static readonly HashSet<string> SkipClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "MultitaskingViewFrame", "ForegroundStaging",
        "XamlExplorerHostIslandWindow", "SysShadow"
    };

    /// <summary>按 Z 序查找屏幕物理坐标 (screenX, screenY) 命中的顶层窗口矩形（物理像素）</summary>
    public static bool TryGetWindowAt(int screenX, int screenY, out System.Drawing.Rectangle bounds)
    {
        bounds = System.Drawing.Rectangle.Empty;
        var ownPid = (uint)Environment.ProcessId;
        System.Drawing.Rectangle? found = null;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == ownPid) return true;

            var ex = GetWindowLong(hWnd, GWL_EXSTYLE);
            if ((ex & (int)WS_EX_TOOLWINDOW) != 0) return true;

            // 无标题窗口多为桌面、托盘、输入法候选等辅助窗，跳过
            if (GetWindowTextLength(hWnd) == 0) return true;

            var cls = new StringBuilder(128);
            if (GetClassName(hWnd, cls, cls.Capacity) > 0 && SkipClasses.Contains(cls.ToString())) return true;

            // DWM 合成隐藏（cloaked）窗口不可见，跳过
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            RectOf(hWnd, out var r);
            if (r.Width <= 0 || r.Height <= 0) return true;
            if (screenX < r.Left || screenX >= r.Right || screenY < r.Top || screenY >= r.Bottom) return true;

            found = r;
            return false; // 第一个命中的就是 Z 序最顶、鼠标实际点到的窗口
        }, IntPtr.Zero);

        if (found == null) return false;
        bounds = found.Value;
        return true;
    }

    /// <summary>按 Z 序查找屏幕物理坐标 (screenX, screenY) 命中的顶层窗口句柄（滚动长截图定位目标窗口用）</summary>
    public static bool TryGetWindowHandleAt(int screenX, int screenY, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        var ownPid = (uint)Environment.ProcessId;
        IntPtr found = IntPtr.Zero;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;

            GetWindowThreadProcessId(h, out var pid);
            if (pid == ownPid) return true;

            var ex = GetWindowLong(h, GWL_EXSTYLE);
            if ((ex & (int)WS_EX_TOOLWINDOW) != 0) return true;

            if (GetWindowTextLength(h) == 0) return true;

            var cls = new StringBuilder(128);
            if (GetClassName(h, cls, cls.Capacity) > 0 && SkipClasses.Contains(cls.ToString())) return true;

            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            RectOf(h, out var r);
            if (r.Width <= 0 || r.Height <= 0) return true;
            if (screenX < r.Left || screenX >= r.Right || screenY < r.Top || screenY >= r.Bottom) return true;

            found = h;
            return false;
        }, IntPtr.Zero);

        hwnd = found;
        return found != IntPtr.Zero;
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
