using System.Windows;
using System.Windows.Interop;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 滚动长截图进度浮层：置顶、不抢焦点、不拦截鼠标。
/// 放在选区所在屏幕的角落且避开选区，否则会被 GDI 截屏一起拍进长图。
/// 若选区几乎占满整个屏幕（找不到不相交的位置），则不显示。
/// </summary>
public partial class ScrollCaptureHud : Window
{
    public ScrollCaptureHud()
    {
        InitializeComponent();
    }

    /// <summary>显示并定位到不与选区相交的屏幕角落；返回 false 表示没位置（已隐藏）</summary>
    public bool ShowAwayFrom(System.Drawing.Rectangle selectionPhys)
    {
        TxtStatus.Text = "等待滚动…";
        Show();
        UpdateLayout();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // 不抢焦点、不拦截鼠标、不进 Alt+Tab
        var ex = Win32Api.GetWindowLong(hwnd, Win32Api.GWL_EXSTYLE);
        Win32Api.SetWindowLong(hwnd, Win32Api.GWL_EXSTYLE,
            ex | (int)(Win32Api.WS_EX_NOACTIVATE | Win32Api.WS_EX_TRANSPARENT | Win32Api.WS_EX_TOOLWINDOW));

        var w = (int)Math.Ceiling(ActualWidth > 0 ? ActualWidth : 380);
        var h = (int)Math.Ceiling(ActualHeight > 0 ? ActualHeight : 100);
        var work = System.Windows.Forms.Screen.FromRectangle(selectionPhys).WorkingArea;
        const int margin = 16;

        var candidates = new[]
        {
            new System.Drawing.Rectangle(work.Right - w - margin, work.Top + margin, w, h),                  // 右上
            new System.Drawing.Rectangle(work.Right - w - margin, work.Bottom - h - margin, w, h),            // 右下
            new System.Drawing.Rectangle(work.Left + margin, work.Top + margin, w, h),                        // 左上
            new System.Drawing.Rectangle(work.Left + margin, work.Bottom - h - margin, w, h),                 // 左下
            new System.Drawing.Rectangle((work.Left + work.Right - w) / 2, work.Top + margin, w, h),          // 上中
            new System.Drawing.Rectangle((work.Left + work.Right - w) / 2, work.Bottom - h - margin, w, h),   // 下中
        };

        foreach (var r in candidates)
        {
            var padded = new System.Drawing.Rectangle(r.X - 8, r.Y - 8, r.Width + 16, r.Height + 16);
            if (padded.IntersectsWith(selectionPhys)) continue;
            Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, r.X, r.Y, 0, 0,
                Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE);
            return true;
        }

        Hide();
        return false;
    }

    public void SetStatus(string text)
    {
        try { TxtStatus.Text = text; } catch { /* 窗口关闭后忽略 */ }
    }
}
