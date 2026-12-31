using SharpCapture.Views;

namespace SharpCapture.Services;

/// <summary>
/// 贴图窗管理器：统一持有所有贴图窗，并响应全局 Ctrl 状态切换穿透/交互。
/// 因为贴图窗穿透时收不到键盘事件，Ctrl 状态必须由全局钩子捕获后转发。
/// </summary>
public sealed class PinWindowManager
{
    private readonly List<PinWindow> _windows = new();
    private bool _ctrlHeld;

    /// <summary>当前贴图数量</summary>
    public int Count => _windows.Count;

    /// <summary>是否启用点击穿透模式（按住 Ctrl 临时恢复交互）；P0-6</summary>
    public bool ClickThrough { get; set; }

    /// <summary>新建贴图窗并显示；physicalRegion 为选区整屏物理坐标，空则按系统默认位置</summary>
    public PinWindow Create(System.Drawing.Bitmap bitmap, double opacity,
        System.Drawing.Rectangle? physicalRegion = null)
    {
        var win = new PinWindow(bitmap, opacity, physicalRegion);
        _windows.Add(win);
        win.Closed += (_, _) => _windows.Remove(win);
        win.Show();
        // 点击穿透模式下新贴图也默认穿透，按住 Ctrl 才可交互
        if (ClickThrough) win.SetInteractiveState(false);
        return win;
    }

    /// <summary>把点击穿透模式应用到所有贴图（P0-6）</summary>
    public void ApplyClickThroughMode(bool clickThrough)
    {
        ClickThrough = clickThrough;
        foreach (var win in _windows.ToList())
        {
            try { win.SetInteractiveState(!clickThrough); } catch { /* 忽略个别窗口失败 */ }
        }
    }

    /// <summary>关闭所有贴图窗</summary>
    public void CloseAll()
    {
        foreach (var win in _windows.ToList())
        {
            win.Close();
        }
        _windows.Clear();
    }

    /// <summary>
    /// 由全局键盘钩子调用：Ctrl 按下/松开。
    /// 点击穿透模式下按住 Ctrl 临时恢复贴图交互，松开恢复穿透（P0-6）。
    /// </summary>
    public void OnCtrlStateChanged(bool pressed)
    {
        if (_ctrlHeld == pressed) return;
        _ctrlHeld = pressed;
        if (!ClickThrough) return;
        foreach (var win in _windows.ToList())
        {
            try { win.SetInteractiveState(pressed); } catch { /* 忽略个别窗口失败 */ }
        }
    }
}
