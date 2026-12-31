namespace SharpCapture.Models;

/// <summary>
/// 固定区域截图预设：保存一次调整好的选区，之后可从托盘或设置页一键重新截取该区域。
/// 坐标为整屏物理像素（支持多显示器负坐标），同时记录保存时的虚拟屏幕范围，
/// 便于加载时判断屏幕布局是否变化（变化后仍按坐标尝试截取）。
/// </summary>
public sealed class CaptureRegionPreset
{
    /// <summary>预设唯一标识（热键 / 托盘菜单引用用）</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>显示名称（默认「区域 N」，可在设置页改名）</summary>
    public string Name { get; set; } = "区域";

    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>保存时的虚拟屏幕范围（用于判断显示器/缩放是否变化）</summary>
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }

    public string DisplayText => $"{Name}（{Width} × {Height} @ {X},{Y}）";
}
