using System.Windows;
using System.Windows.Interop;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 滚动长截图期间的遮罩层：铺满整个虚拟屏幕，选区外变暗、选区内镂空露出下方真实窗口，
/// 并在选区外沿画一圈亮蓝边框。因为抓屏只抓选区内部，暗化层与边框都在选区外，
/// 不会被拍进长图。整个窗口鼠标穿透、不抢焦点、不进 Alt+Tab。
/// 支持多屏负坐标（DIP 与物理像素按虚拟屏比例换算）。
/// </summary>
public partial class ScrollSelectionFrame : Window
{
    // 边框外扩的物理像素余量：让 2px 边框完全落在选区之外，避免侵入选区被 GDI 拍进长图
    private const int MarginPx = 6;
    private System.Drawing.Rectangle _physicalBounds;

    public ScrollSelectionFrame()
    {
        InitializeComponent();
    }

    /// <summary>把遮罩铺满虚拟屏，并在 region（物理像素矩形，可含多屏负坐标）外沿变暗/画框</summary>
    public void ShowAround(System.Drawing.Rectangle region)
    {
        var vb = System.Windows.Forms.SystemInformation.VirtualScreen;
        _physicalBounds = new System.Drawing.Rectangle(vb.X, vb.Y, vb.Width, vb.Height);

        // 窗口铺满整个虚拟屏（按 DIP 定位，多屏负坐标由 TransformFromDevice 换算）
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var toDip = source.CompositionTarget.TransformFromDevice;
            var tl = toDip.Transform(new System.Windows.Point(vb.X, vb.Y));
            var br = toDip.Transform(new System.Windows.Point(vb.X + vb.Width, vb.Y + vb.Height));
            Left = tl.X;
            Top = tl.Y;
            Width = br.X - tl.X;
            Height = br.Y - tl.Y;
        }
        else
        {
            Left = vb.X;
            Top = vb.Y;
            Width = vb.Width;
            Height = vb.Height;
        }

        Show();
        UpdateLayout();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // 置顶、不激活、鼠标穿透（滚轮/左键要穿透到下面的目标窗口）、不进 Alt+Tab
        var ex = Win32Api.GetWindowLong(hwnd, Win32Api.GWL_EXSTYLE);
        Win32Api.SetWindowLong(hwnd, Win32Api.GWL_EXSTYLE,
            ex | (int)(Win32Api.WS_EX_NOACTIVATE | Win32Api.WS_EX_TRANSPARENT | Win32Api.WS_EX_TOOLWINDOW));

        // 直接用物理像素定位到虚拟屏，绕开多屏 DPI 缩放误差
        Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, vb.X, vb.Y, vb.Width, vb.Height,
            Win32Api.SWP_NOACTIVATE);

        // 选区物理矩形 → 本窗口 DIP 坐标（相对虚拟屏左上角）
        var tlDip = PhysicalToDip(region.Left, region.Top);
        var brDip = PhysicalToDip(region.Right, region.Bottom);
        var l = tlDip.X;
        var t = tlDip.Y;
        var r = brDip.X;
        var b = brDip.Y;

        // 四块暗化矩形围出选区洞口
        var aw = ActualWidth;
        var ah = ActualHeight;
        SetRect(DimTop, 0, 0, aw, t);
        SetRect(DimBottom, 0, b, aw, ah - b);
        SetRect(DimLeft, 0, t, l, b - t);
        SetRect(DimRight, r, t, aw - r, b - t);

        // 边框画在选区外沿（外扩几像素，确保边框落在选区外）
        var pad = MarginPx / DpiScale();
        Frame.Margin = new Thickness(Math.Max(0, l - pad), Math.Max(0, t - pad), 0, 0);
        Frame.Width = Math.Max(0, (r - l) + pad * 2);
        Frame.Height = Math.Max(0, (b - t) + pad * 2);
    }

    private System.Windows.Point PhysicalToDip(int px, int py)
    {
        if (_physicalBounds.Width <= 0 || _physicalBounds.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return new System.Windows.Point(0, 0);
        return new System.Windows.Point(
            (px - _physicalBounds.X) * ActualWidth / _physicalBounds.Width,
            (py - _physicalBounds.Y) * ActualHeight / _physicalBounds.Height);
    }

    private double DpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
            return source.CompositionTarget.TransformFromDevice.M11;
        return 1.0;
    }

    private static void SetRect(FrameworkElement rect, double left, double top, double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            rect.Visibility = Visibility.Collapsed;
            return;
        }
        rect.Visibility = Visibility.Visible;
        rect.Margin = new Thickness(left, top, 0, 0);
        rect.Width = width;
        rect.Height = height;
    }
}
