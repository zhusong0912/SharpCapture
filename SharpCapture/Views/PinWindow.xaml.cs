using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 贴图窗：无边框置顶、可拖拽移动、滚轮缩放、透明度可调。
/// - 默认可直接交互：左键拖动、点右上角 ✕ 关闭、右键菜单复制/关闭、Esc 关闭
/// - 默认按 1:1 物理像素显示（窗口 DIP 尺寸 = 图片像素 / 系统 DPI 缩放），保证截图清晰不发糊
/// - 鼠标进入窗口时显示蓝色边框并高亮关闭按钮
/// </summary>
public partial class PinWindow : Window
{
    private double _opacity;
    private int _pixelWidth;
    private int _pixelHeight;
    private double _zoom = 1.0; // 1.0 = 1:1 物理像素
    private bool _interactive = true;
    private bool _sized;

    public PinWindow()
    {
        InitializeComponent();
    }

    /// <summary>用截图 Bitmap 创建贴图窗（构造后即释放源位图：ToBitmapSource 已把像素拷入新缓冲）</summary>
    public PinWindow(System.Drawing.Bitmap bitmap, double opacity = 1.0) : this()
    {
        BitmapSource source;
        using (bitmap)
        {
            source = ScreenCaptureService.ToBitmapSource(bitmap);
        }
        DisplayImage.Source = source;
        InitSource(source, opacity);
    }

    /// <summary>用已有 BitmapSource 创建贴图窗</summary>
    public PinWindow(BitmapSource source, double opacity = 1.0) : this()
    {
        DisplayImage.Source = source;
        InitSource(source, opacity);
    }

    private void InitSource(BitmapSource source, double opacity)
    {
        // 记录图片原始像素尺寸；窗口尺寸在 Loaded 时按当前显示器 DPI 换算成 DIP，
        // 使物理像素 1:1 映射（高缩放屏上若直接把像素数当 DIP 用，会被系统再放大 1.25/1.5 倍而发糊）
        _pixelWidth = source.PixelWidth;
        _pixelHeight = source.PixelHeight;
        _opacity = Math.Clamp(opacity, 0.1, 1.0);
        Opacity = _opacity;
        Width = _pixelWidth;
        Height = _pixelHeight;
    }

    /// <summary>按当前窗口 DPI 与缩放倍率，把窗口 DIP 尺寸设为让图片 1:1（或按 _zoom）显示</summary>
    private void ApplyPixelSize()
    {
        if (_pixelWidth <= 0 || _pixelHeight <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        Width = _pixelWidth * _zoom / sx;
        Height = _pixelHeight * _zoom / sy;
        _sized = true;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyPixelSize();
        // 默认即可交互（可拖动、可点关闭），不再默认点击穿透
        SetInteractiveState(true);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && _interactive)
        {
            DragMove();
        }
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_interactive) return;
        const double step = 1.1;
        var factor = e.Delta > 0 ? step : 1.0 / step;
        var newZoom = _zoom * factor;

        // 以物理像素约束最小/最大尺寸：缩放范围约 0.2 ~ 8 倍，且尺寸保持在 80x60 ~ 7680x4320 物理像素内
        var physW = _pixelWidth * newZoom;
        var physH = _pixelHeight * newZoom;
        if (physW < 80 || physH < 60 || physW > 7680 || physH > 4320) return;

        _zoom = newZoom;
        ApplyPixelSize();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CloseButton.Opacity = 1.0;
        HighlightBorder.Visibility = _interactive ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CloseButton.Opacity = 0.85;
        HighlightBorder.Visibility = Visibility.Collapsed;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DisplayImage.Source is BitmapSource bs)
            {
                System.Windows.Clipboard.SetImage(bs);
            }
        }
        catch
        {
            // 剪贴板被占用等异常忽略，不影响关闭
        }
    }

    /// <summary>
    /// 切换交互 / 点击穿透。默认 true（可交互）；保留接口供后续“穿透模式”使用。
    /// </summary>
    public void SetInteractiveState(bool interactive)
    {
        _interactive = interactive;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        // 句柄尚未创建（如构造期调用）时只记录状态，Loaded 时会再应用一次
        if (hwnd != IntPtr.Zero)
        {
            Win32Api.SetClickThrough(hwnd, !interactive);
        }
        HighlightBorder.Visibility = interactive && IsMouseOver && _sized
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
