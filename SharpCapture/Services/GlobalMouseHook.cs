using System.Runtime.InteropServices;

namespace SharpCapture.Services;

/// <summary>
/// 全局低级鼠标钩子（WH_MOUSE_LL）。
/// 用于滚动长截图：左键按下时触发结束采集，并吞掉这次点击，避免误操作被截窗口
/// （例如点开链接、改变选中项）。必须在有消息循环的线程（WPF UI 线程）安装/卸载。
/// 若设置了 <see cref="ShouldIgnoreClick"/>，落在其中的点击（例如实时预览面板上的功能按钮）
/// 会被放行给目标窗口，不触发结束采集、也不吞掉。
/// 注意：钩子回调里只做极轻量的事（置标志位/矩形判断），避免阻塞系统鼠标输入。
/// </summary>
public sealed class GlobalMouseHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    /// <summary>低级鼠标钩子回调的附加结构（含屏幕坐标）</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookStruct
    {
        public PointStruct Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private IntPtr _hookId = IntPtr.Zero;
    private readonly HookProc _proc;
    private bool _active = true;
    private bool _swallowUp;

    /// <summary>左键按下（该次按下会被吞掉，不会传给其它窗口）；只触发一次</summary>
    public event Action? LeftButtonDown;

    /// <summary>
    /// 返回 true 表示这次点击应放行给目标窗口（例如落在实时预览面板的按钮上），
    /// 不触发 LeftButtonDown、也不吞掉。参数为屏幕物理坐标。
    /// </summary>
    public Func<System.Drawing.Point, bool>? ShouldIgnoreClick { get; set; }

    public GlobalMouseHook()
    {
        _proc = HookCallback;
    }

    /// <summary>安装钩子（WPF UI 线程调用）</summary>
    public void Install()
    {
        if (_hookId != IntPtr.Zero) return;
        using var curProcess = System.Diagnostics.Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookId = SetWindowsHookEx(WH_MOUSE_LL, _proc,
            GetModuleHandle(curModule?.ModuleName ?? string.Empty), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg == WM_LBUTTONDOWN && _active)
            {
                // 落在实时预览面板上的点击放行给按钮，不当作「结束截图」
                if (ShouldIgnoreClick != null)
                {
                    try
                    {
                        var mhs = Marshal.PtrToStructure<MouseHookStruct>(lParam);
                        var pt = new System.Drawing.Point(mhs.Pt.X, mhs.Pt.Y);
                        if (ShouldIgnoreClick(pt))
                            return CallNextHookEx(_hookId, nCode, wParam, lParam);
                    }
                    catch { /* 解析失败则按普通点击处理 */ }
                }

                // 吞掉用于「结束截图」的这次点击，并停止继续拦截
                _active = false;
                _swallowUp = true;
                try { LeftButtonDown?.Invoke(); } catch { /* ignore */ }
                return (IntPtr)1;
            }
            if (msg == WM_LBUTTONUP && _swallowUp)
            {
                _swallowUp = false;
                return (IntPtr)1; // 对应的抬起也吞掉，避免目标窗口只收到抬起
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _active = false;
        _swallowUp = false;
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
