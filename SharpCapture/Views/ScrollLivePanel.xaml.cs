using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 滚动长截图期间的实时预览面板：角落显示，避开选区（否则会被 GDI 抓屏拍进长图）。
/// 实时显示已拼接内容的缩略图与帧数/高度，底部提供 复制/保存/贴图/完成/取消 功能按钮。
/// 面板本身可接收鼠标（按钮可点），但不抢焦点、不进 Alt+Tab；全局鼠标钩子对落在面板内的点击放行。
/// </summary>
public partial class ScrollLivePanel : Window
{
    /// <summary>功能按钮点击：tag 为 Copy / Save / Pin / Finish / Cancel</summary>
    public event Action<string>? ActionRequested;

    // 面板的物理像素矩形（供全局鼠标钩子判断是否放行点击）
    private System.Drawing.Rectangle _physRect;

    public ScrollLivePanel()
    {
        InitializeComponent();
    }

    /// <summary>显示并定位到不与选区相交的屏幕角落；返回 false 表示没位置（已隐藏）</summary>
    public bool ShowAwayFrom(System.Drawing.Rectangle selectionPhys)
    {
        TxtStatus.Text = "等待滚动…";
        TxtInfo.Text = "";
        ThumbImage.Source = null;
        ThumbPlaceholder.Visibility = Visibility.Visible;
        Show();
        UpdateLayout();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // 不抢焦点、不进 Alt+Tab；注意不能加 WS_EX_TRANSPARENT，否则按钮收不到点击
        var ex = Win32Api.GetWindowLong(hwnd, Win32Api.GWL_EXSTYLE);
        Win32Api.SetWindowLong(hwnd, Win32Api.GWL_EXSTYLE,
            ex | (int)(Win32Api.WS_EX_NOACTIVATE | Win32Api.WS_EX_TOOLWINDOW));

        // 用实际窗口尺寸（物理像素），避免高 DPI 下 ActualWidth/ActualHeight 的 DIP 值偏小
        GetWindowRect(hwnd, out var raw);
        var w = raw.Right - raw.Left > 1 ? raw.Right - raw.Left
            : (int)Math.Ceiling(ActualWidth > 0 ? ActualWidth : 248);
        var h = raw.Bottom - raw.Top > 1 ? raw.Bottom - raw.Top
            : (int)Math.Ceiling(ActualHeight > 0 ? ActualHeight : 290);
        var work = System.Windows.Forms.Screen.FromRectangle(selectionPhys).WorkingArea;
        const int margin = 16;
        const int gap = 12;

        int FitX(int x) => Math.Max(work.Left + margin, Math.Min(x, work.Right - w - margin));
        int FitY(int y) => Math.Max(work.Top + margin, Math.Min(y, work.Bottom - h - margin));
        var midY = FitY(selectionPhys.Top + (selectionPhys.Height - h) / 2);

        var candidates = new[]
        {
            // 优先贴着选区外侧，跟着选区走（选区右 → 左 → 下 → 上）
            new System.Drawing.Rectangle(FitX(selectionPhys.Right + gap), midY, w, h),
            new System.Drawing.Rectangle(FitX(selectionPhys.Left - w - gap), midY, w, h),
            new System.Drawing.Rectangle(FitX(selectionPhys.Left), FitY(selectionPhys.Bottom + gap), w, h),
            new System.Drawing.Rectangle(FitX(selectionPhys.Left), FitY(selectionPhys.Top - h - gap), w, h),
            // 实在放不下才退回屏幕角落
            new System.Drawing.Rectangle(work.Right - w - margin, work.Top + margin, w, h),                  // 右上
            new System.Drawing.Rectangle(work.Right - w - margin, work.Bottom - h - margin, w, h),            // 右下
            new System.Drawing.Rectangle(work.Left + margin, work.Top + margin, w, h),                        // 左上
            new System.Drawing.Rectangle(work.Left + margin, work.Bottom - h - margin, w, h),                 // 左下
        };

        foreach (var r in candidates)
        {
            var padded = new System.Drawing.Rectangle(r.X - 8, r.Y - 8, r.Width + 16, r.Height + 16);
            if (padded.IntersectsWith(selectionPhys)) continue;
            PlaceAt(hwnd, r);
            RefreshBounds();
            return true;
        }

        // 找不到不相交的位置：宁可隐藏，也不能让面板被拍进长图。
        // 此时用户仍可用左键结束，结果会在功能齐全的长图预览窗里打开（含复制/保存/贴图）。
        Hide();
        _physRect = System.Drawing.Rectangle.Empty;
        return false;
    }

    private static void PlaceAt(IntPtr hwnd, System.Drawing.Rectangle r)
    {
        Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, r.X, r.Y, 0, 0,
            Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE);
    }

    // 记录物理矩形：ShowAwayFrom 里 SetWindowPos 后回读一次，供 ContainsPoint 用
    public void RefreshBounds()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        GetWindowRect(hwnd, out var r);
        _physRect = System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>屏幕物理坐标是否落在面板内（全局鼠标钩子据此放行点击）</summary>
    public bool ContainsPoint(System.Drawing.Point physical)
        => IsVisible && _physRect.Contains(physical);

    public void SetStatus(string text, int frames, int height)
    {
        try
        {
            TxtStatus.Text = text;
            TxtInfo.Text = frames > 0 ? $"{frames} 帧 · {height} px" : "";
        }
        catch { /* 窗口关闭后忽略 */ }
    }

    /// <summary>更新实时缩略图；传入的 bitmap 所有权归本方法，用完即释放</summary>
    public void UpdateThumbnail(System.Drawing.Bitmap? thumb)
    {
        if (thumb == null) return;
        try
        {
            var source = ScreenCaptureService.ToBitmapSource(thumb);
            source.Freeze();
            ThumbImage.Source = source;
            ThumbPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch { /* 缩略图更新失败不影响采集 */ }
        finally
        {
            try { thumb.Dispose(); } catch { /* ignore */ }
        }
    }

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag?.ToString() ?? string.Empty;
        ActionRequested?.Invoke(tag);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectStruct rect);
}
