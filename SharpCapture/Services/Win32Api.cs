using System.Runtime.InteropServices;

namespace SharpCapture.Services;

/// <summary>
/// Win32 API 集中封装。
/// 注意：本项目启用 UseWindowsForms，System.Windows.Forms 与 System.Windows 有大量同名类型，
/// 本文件只做 P/Invoke，不涉及 UI 类型，调用方需自行处理别名。
/// </summary>
internal static class Win32Api
{
    // ===== 全局热键 =====
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    public const int WM_HOTKEY = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // ===== 窗口样式 / 点击穿透 =====
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TRANSPARENT = 0x00000020L;
    public const long WS_EX_LAYERED = 0x00080000L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    // ===== DPI 感知 =====
    // PER_MONITOR_AWARE_V2 = -4，必须在创建任何窗口前调用
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    public static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);

    // ===== 鼠标光标（悬浮球用，阶段 02）=====
    public const int IDC_IBEAM = 32513; // 文本选择光标 (I-beam)

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>判断当前鼠标是否为文本选择光标（I-beam）</summary>
    public static bool IsTextSelectingCursor()
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info)) return false;
        var iBeam = LoadCursor(IntPtr.Zero, IDC_IBEAM);
        return info.hCursor == iBeam;
    }

    // ===== 键盘模拟（划词取词用）=====
    public const byte VK_CONTROL = 0x11;
    public const byte VK_MENU = 0x12;   // Alt
    public const byte VK_SHIFT = 0x10;
    public const byte VK_LWIN = 0x5B;
    public const byte VK_RWIN = 0x5C;
    public const byte VK_C = 0x43;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    /// <summary>释放可能卡住的修饰键，防止模拟 Ctrl+C 时修饰键状态残留</summary>
    public static void ReleaseModifierKeys()
    {
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_RWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>模拟 Ctrl+C（异步延时，避免在 WPF UI 线程 Thread.Sleep 阻塞）</summary>
    public static async Task SimulateCtrlCAsync()
    {
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        await Task.Delay(10);
        keybd_event(VK_C, 0, 0, UIntPtr.Zero);
        await Task.Delay(10);
        keybd_event(VK_C, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>剪贴板内容变更序号：用于轮询等待 Ctrl+C 真正写入完成，替代固定长延时</summary>
    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    // ===== 剪贴板（带重试的可靠写入）=====
    public const uint CF_UNICODETEXT = 13;
    public const uint CF_DIB = 8;
    public const uint GMEM_MOVEABLE = 0x0002;
    public const int ERROR_ACCESS_DENIED = 5;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalFree(IntPtr hMem);

    // ===== 窗口置顶 / 焦点 =====
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>
    /// 设置/取消窗口点击穿透。
    /// 开启穿透后鼠标事件会穿透到下方窗口；Ctrl 临时恢复交互时调用 false。
    /// </summary>
    public static void SetClickThrough(IntPtr hWnd, bool enabled)
    {
        var exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
        if (enabled)
        {
            SetWindowLong(hWnd, GWL_EXSTYLE, exStyle | (int)WS_EX_TRANSPARENT);
        }
        else
        {
            SetWindowLong(hWnd, GWL_EXSTYLE, exStyle & ~(int)WS_EX_TRANSPARENT);
        }
    }

    // ===== 滚动长截图：窗口激活 / 光标 / 滚轮 / 浮层定位 =====
    public const long WS_EX_NOACTIVATE = 0x08000000L;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint GA_ROOT = 2;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOACTIVATE = 0x0010;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>发送鼠标滚轮（delta &gt; 0 向上，&lt; 0 向下；一格 120）</summary>
    public static void SendWheel(int delta)
    {
        mouse_event(MOUSEEVENTF_WHEEL, 0, 0, delta, UIntPtr.Zero);
    }

    /// <summary>
    /// 把窗口带到前台。SetForegroundWindow 受前台锁限制时，附加当前前台线程输入后重试。
    /// </summary>
    public static bool ForceForegroundWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        if (GetForegroundWindow() == hWnd) return true;
        try
        {
            if (SetForegroundWindow(hWnd)) return true;

            var currentThread = GetCurrentThreadId();
            var foreground = GetForegroundWindow();
            var foregroundThread = foreground != IntPtr.Zero
                ? GetWindowThreadProcessId(foreground, out _)
                : 0;
            var targetThread = GetWindowThreadProcessId(hWnd, out _);

            if (foregroundThread != 0 && foregroundThread != currentThread)
                AttachThreadInput(currentThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != currentThread)
                AttachThreadInput(currentThread, targetThread, true);

            SetForegroundWindow(hWnd);

            if (targetThread != 0 && targetThread != currentThread)
                AttachThreadInput(currentThread, targetThread, false);
            if (foregroundThread != 0 && foregroundThread != currentThread)
                AttachThreadInput(currentThread, foregroundThread, false);
        }
        catch
        {
            // 前台切换失败不影响后续流程
        }
        return GetForegroundWindow() == hWnd;
    }
}
