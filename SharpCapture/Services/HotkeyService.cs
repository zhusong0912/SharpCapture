using System.Windows;
using System.Windows.Interop;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 全局热键服务。
/// 用一个隐藏的消息窗口（HwndSource）接收 WM_HOTKEY，避免主窗口隐藏后失效。
/// 热键注册前检测占用，冲突时通过回调通知 UI 提示改绑。
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private HwndSource? _hwndSource;
    private readonly Dictionary<int, HotkeyConfig> _registered = new();
    private Action<HotkeyConfig>? _onTriggered;
    private Action<string>? _onConflict;
    private const int HotkeyIdBase = 0x5000;

    /// <summary>
    /// 初始化消息窗口钩子。
    /// 必须在 App 启动早期调用，创建一个没有视觉的隐藏窗口。
    /// </summary>
    public void Initialize(Action<HotkeyConfig> onTriggered, Action<string> onConflict)
    {
        _onTriggered = onTriggered;
        _onConflict = onConflict;

        var parameters = new HwndSourceParameters("SharpCaptureHotkeyWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,          // 普通窗口风格
            ParentWindow = IntPtr.Zero,
            TreatAsInputRoot = false
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    /// <summary>按配置注册所有热键。返回成功注册的数量。</summary>
    public int RegisterAll(IEnumerable<HotkeyConfig> configs)
    {
        if (_hwndSource == null)
            throw new InvalidOperationException("HotkeyService 未初始化，请先调用 Initialize");

        var successCount = 0;
        var id = HotkeyIdBase;
        foreach (var config in configs)
        {
            // 未绑定（0/0 或显示为「未设置」）的动作跳过，不占用热键也不报冲突
            if (config.Modifiers == 0 || config.Key == 0 || string.IsNullOrEmpty(config.Display) || config.Display == "未设置")
                continue;

            // MOD_NOREPEAT 防止长按重复触发
            var modifiers = config.Modifiers | Win32Api.MOD_NOREPEAT;
            var ok = Win32Api.RegisterHotKey(_hwndSource.Handle, id, modifiers, config.Key);
            if (ok)
            {
                _registered[id] = config;
                successCount++;
            }
            else
            {
                _onConflict?.Invoke($"{config.Display}（{config.Action}）被其他程序占用，请在设置中改绑");
            }
            id++;
        }
        return successCount;
    }

    /// <summary>重新注册全部热键（设置改动后调用，即时生效）</summary>
    public int ReRegisterAll(IEnumerable<HotkeyConfig> configs)
    {
        UnregisterAll();
        return RegisterAll(configs);
    }

    /// <summary>注销所有热键</summary>
    public void UnregisterAll()
    {
        if (_hwndSource == null) return;
        foreach (var id in _registered.Keys)
        {
            Win32Api.UnregisterHotKey(_hwndSource.Handle, id);
        }
        _registered.Clear();
    }

    /// <summary>窗口消息过程：处理 WM_HOTKEY</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Api.WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (_registered.TryGetValue(id, out var config))
            {
                _onTriggered?.Invoke(config);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource?.Dispose();
        _hwndSource = null;
    }
}
