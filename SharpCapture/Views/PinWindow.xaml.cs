using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SharpCapture.Services;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using PixelFormats = System.Windows.Media.PixelFormats;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace SharpCapture.Views;

/// <summary>
/// 贴图窗：无边框置顶、可拖拽移动、滚轮缩放、透明度可调。
/// - 默认可直接交互：左键拖动、点右上角 ✕ 关闭、右键中文菜单复制/关闭、Esc 关闭
/// - 默认按 1:1 物理像素显示（窗口 DIP 尺寸 = 图片像素 / 系统 DPI 缩放），保证截图清晰不发糊
/// - 贴图加载后后台识别文字，按 OCR 字符框叠加可选文字层，支持跨行精准拖选与右键复制
/// </summary>
public partial class PinWindow : Window
{
    private double _opacity;
    private int _pixelWidth;
    private int _pixelHeight;
    private double _zoom = 1.0; // 1.0 = 1:1 物理像素
    private bool _interactive = true;
    private bool _sized;
    private bool _topMost = true;
    private bool _closed;
    private bool _ocrLoading;
    private IReadOnlyList<OcrTextLine> _ocrLines = Array.Empty<OcrTextLine>();
    private System.Drawing.Rectangle? _initialPhysicalRegion;

    // 字符级可选文字层：命中区与高亮矩形均按 OCR 字符框生成，不依赖字体度量
    private Canvas? _selectionCanvas;
    private Canvas? _hitCanvas;
    private readonly List<Rectangle> _hitAreas = new();
    private readonly List<Rectangle> _highlightRects = new();
    private (int Line, int Char)? _selAnchor;
    private (int Line, int Char)? _selFocus;
    private bool _selecting;
    private readonly DispatcherTimer _zoomIndicatorTimer;

    public PinWindow()
    {
        InitializeComponent();
        // 缩放百分比提示：显示约 0.9 秒后自动淡出隐藏
        _zoomIndicatorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _zoomIndicatorTimer.Tick += (_, _) =>
        {
            _zoomIndicatorTimer.Stop();
            ZoomIndicator.Visibility = Visibility.Collapsed;
        };
    }

    /// <summary>用截图 Bitmap 创建贴图窗（构造后即释放源位图：ToBitmapSource 已把像素拷入新缓冲）</summary>
    public PinWindow(System.Drawing.Bitmap bitmap, double opacity = 1.0,
        System.Drawing.Rectangle? physicalRegion = null) : this()
    {
        BitmapSource source;
        using (bitmap)
        {
            source = ScreenCaptureService.ToBitmapSource(bitmap);
        }
        DisplayImage.Source = source;
        InitSource(source, opacity, physicalRegion);
    }

    /// <summary>用已有 BitmapSource 创建贴图窗</summary>
    public PinWindow(BitmapSource source, double opacity = 1.0,
        System.Drawing.Rectangle? physicalRegion = null) : this()
    {
        DisplayImage.Source = source;
        InitSource(source, opacity, physicalRegion);
    }

    private void InitSource(BitmapSource source, double opacity, System.Drawing.Rectangle? physicalRegion)
    {
        // 记录图片原始像素尺寸；窗口尺寸在 OnSourceInitialized 时按当前显示器 DPI 换算成 DIP，
        // 使物理像素 1:1 映射（高缩放屏上若直接把像素数当 DIP 用，会被系统再放大 1.25/1.5 倍而发糊）
        _pixelWidth = source.PixelWidth;
        _pixelHeight = source.PixelHeight;
        _opacity = Math.Clamp(opacity, 0.1, 1.0);
        Opacity = _opacity;
        Width = _pixelWidth;
        Height = _pixelHeight;
        _initialPhysicalRegion = physicalRegion is { IsEmpty: false } r ? r : null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 贴图精准落在原截屏位置：物理像素坐标按所在显示器 DPI 换算成 WPF DIP
        if (_initialPhysicalRegion is { } rect)
        {
            var (sx, sy) = GetWindowDpiScale();
            Left = rect.X / sx;
            Top = rect.Y / sy;
        }
        ApplyPixelSize();
    }

    /// <summary>按当前窗口 DPI 与缩放倍率，把窗口 DIP 尺寸设为让图片 1:1（或按 _zoom）显示</summary>
    private void ApplyPixelSize()
    {
        if (_pixelWidth <= 0 || _pixelHeight <= 0) return;
        var (sx, sy) = GetWindowDpiScale();
        Width = _pixelWidth * _zoom / sx;
        Height = _pixelHeight * _zoom / sy;
        TextOverlay.Width = Width;
        TextOverlay.Height = Height;
        _sized = true;
        UpdateTextOverlayLayout();
    }

    private (double Sx, double Sy) GetWindowDpiScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 文字层与图片共用同一份中文右键菜单
        TextOverlay.ContextMenu = PinMenu;
        // 默认即可交互（可拖动、可点关闭），不再默认点击穿透
        SetInteractiveState(true);
        // 贴图加载后后台识别一次，叠加字符级可选文字层
        _ = StartSelectableTextOcrAsync();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closed = true;
        _zoomIndicatorTimer.Stop();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || !_interactive) return;
        // 点右上角按钮或文字层时不触发窗口拖动
        if (e.OriginalSource is DependencyObject src)
        {
            if (IsAncestor(TopMostButton, src) || IsAncestor(CloseButton, src) || IsAncestor(TextOverlay, src))
                return;
        }
        DragMove();
    }

    private static bool IsAncestor(DependencyObject ancestor, DependencyObject? child)
    {
        while (child != null)
        {
            if (ReferenceEquals(child, ancestor)) return true;
            child = VisualTreeHelper.GetParent(child) as DependencyObject;
        }
        return false;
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
        ShowZoomIndicator();
    }

    /// <summary>在贴图底部短暂显示当前缩放百分比（如 110%）。</summary>
    private void ShowZoomIndicator()
    {
        ZoomIndicatorText.Text = $"{Math.Round(_zoom * 100)}%";
        ZoomIndicator.Visibility = Visibility.Visible;
        _zoomIndicatorTimer.Stop();
        _zoomIndicatorTimer.Start();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (TryCopySelectedText()) e.Handled = true;
        }
    }

    /// <summary>复制当前选中的文字；没有选中或选区为空时返回 false。</summary>
    private bool TryCopySelectedText()
    {
        var text = GetSelectedText();
        if (string.IsNullOrEmpty(text)) return false;
        ClipboardHelper.SetText(text);
        return true;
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

    private void ToggleTopMost_Click(object sender, RoutedEventArgs e)
    {
        _topMost = !_topMost;
        Topmost = _topMost;
        // 与翻译窗 / 文字识别窗统一：未置顶灰色 #777777，置顶蓝色 #0A84FF
        TopMostButton.Foreground = new SolidColorBrush(_topMost
            ? System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF)
            : System.Windows.Media.Color.FromRgb(0x77, 0x77, 0x77));
        TopMostButton.ToolTip = _topMost ? "取消置顶（右键菜单也可切换）" : "置顶窗口（右键菜单也可切换）";
        MiToggleTopMost.Header = _topMost ? "取消置顶" : "置顶窗口";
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
                ClipboardHelper.SetImage(bs);
            }
        }
        catch
        {
            // 剪贴板被占用等异常忽略，不影响关闭
        }
    }

    /// <summary>后台识别贴图文字，按字符框叠加可选中文本层；失败不影响贴图本身。</summary>
    private async Task StartSelectableTextOcrAsync(bool force = false)
    {
        if (_closed || _ocrLoading || (!force && _ocrLines.Count > 0)) return;
        if (Application.Current is not SharpCapture.App app) return;
        _ocrLoading = true;
        try
        {
            using var gdi = ToGdiBitmap(DisplayImage.Source as BitmapSource);
            if (gdi == null) return;
            var lines = await app.RecognizeImageLinesAsync(gdi);
            if (_closed) return;
            _ocrLines = lines;
            BuildTextOverlay(lines);
        }
        catch
        {
            // OCR 失败不影响贴图显示与拖动
        }
        finally
        {
            _ocrLoading = false;
        }
    }

    private void BuildTextOverlay(IReadOnlyList<OcrTextLine> lines)
    {
        TextOverlay.Children.Clear();
        _hitAreas.Clear();
        _highlightRects.Clear();
        _selAnchor = _selFocus = null;

        _selectionCanvas = new Canvas { IsHitTestVisible = false };
        _hitCanvas = new Canvas { IsHitTestVisible = true };
        TextOverlay.Children.Add(_selectionCanvas);
        TextOverlay.Children.Add(_hitCanvas);

        for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var chars = lines[lineIdx].Chars;
            if (chars.Count == 0) continue;
            // 命中区取该行字符的联合外接框（比 OCR 行框更贴合字形，行间空白仍可拖动贴图）
            var union = new System.Drawing.Rectangle(
                chars.Min(c => c.Bounds.Left), chars.Min(c => c.Bounds.Top),
                chars.Max(c => c.Bounds.Right) - chars.Min(c => c.Bounds.Left),
                chars.Max(c => c.Bounds.Bottom) - chars.Min(c => c.Bounds.Top));
            var hit = new Rectangle
            {
                Fill = Brushes.Transparent,
                Cursor = Cursors.IBeam,
                Tag = union,
            };
            _hitCanvas.Children.Add(hit);
            _hitAreas.Add(hit);
        }
        UpdateTextOverlayLayout();
    }

    private void ApplyPhysicalRect(FrameworkElement element, System.Drawing.Rectangle r, double sx, double sy)
    {
        Canvas.SetLeft(element, r.X * _zoom / sx);
        Canvas.SetTop(element, r.Y * _zoom / sy);
        element.Width = Math.Max(1, r.Width * _zoom / sx);
        element.Height = Math.Max(1, r.Height * _zoom / sy);
    }

    private void UpdateTextOverlayLayout()
    {
        if (_hitCanvas == null || _selectionCanvas == null) return;
        var (sx, sy) = GetWindowDpiScale();
        foreach (var hit in _hitAreas)
            if (hit.Tag is System.Drawing.Rectangle r) ApplyPhysicalRect(hit, r, sx, sy);
        foreach (var hl in _highlightRects)
            if (hl.Tag is System.Drawing.Rectangle r)
                ApplyPhysicalRect(hl, new System.Drawing.Rectangle(r.X - 1, r.Y, r.Width + 2, r.Height), sx, sy);
    }

    /// <summary>把鼠标 DIP 坐标换算为贴图物理像素，命中最近的字符（精确命中优先，容差 2px）。</summary>
    private (int Line, int Char)? HitTestChar(System.Windows.Point dip)
    {
        var (sx, sy) = GetWindowDpiScale();
        var px = dip.X * sx / _zoom;
        var py = dip.Y * sy / _zoom;

        for (var li = 0; li < _ocrLines.Count; li++)
        {
            var chars = _ocrLines[li].Chars;
            for (var ci = 0; ci < chars.Count; ci++)
            {
                var r = chars[ci].Bounds;
                if (px >= r.Left - 2 && px <= r.Right + 2 && py >= r.Top - 2 && py <= r.Bottom + 2)
                    return (li, ci);
            }
        }

        // 落在字符间隙时取同一行最近的字符，避免拖选在字间断开
        var best = double.MaxValue;
        (int Line, int Char)? nearest = null;
        for (var li = 0; li < _ocrLines.Count; li++)
        {
            var chars = _ocrLines[li].Chars;
            if (chars.Count == 0) continue;
            var minY = chars.Min(c => c.Bounds.Top);
            var maxY = chars.Max(c => c.Bounds.Bottom);
            if (py < minY - 4 || py > maxY + 4) continue;
            for (var ci = 0; ci < chars.Count; ci++)
            {
                var r = chars[ci].Bounds;
                var d = Math.Abs(px - (r.Left + r.Right) / 2.0) + Math.Abs(py - (r.Top + r.Bottom) / 2.0) * 0.5;
                if (d < best) { best = d; nearest = (li, ci); }
            }
        }
        return nearest;
    }

    private void TextOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var hit = HitTestChar(e.GetPosition(TextOverlay));
        if (hit == null) return;
        e.Handled = true; // 阻止冒泡触发窗口 DragMove
        _selAnchor = hit;
        _selFocus = hit;
        _selecting = true;
        TextOverlay.CaptureMouse();
        UpdateHighlights();
    }

    private void TextOverlay_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_selecting) return;
        var hit = HitTestChar(e.GetPosition(TextOverlay));
        if (hit == null) return;
        e.Handled = true;
        if (_selFocus == hit) return;
        _selFocus = hit;
        UpdateHighlights();
    }

    private void TextOverlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_selecting) return;
        e.Handled = true;
        _selecting = false;
        if (TextOverlay.IsMouseCaptured) TextOverlay.ReleaseMouseCapture();
    }

    private void TextOverlay_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _selecting = false;
    }

    /// <summary>返回选区覆盖的每一行的起止字符下标（支持跨行）。</summary>
    private (int Line, int StartChar, int EndChar)[] GetSelectedRanges()
    {
        if (_selAnchor is not { } a || _selFocus is not { } f) return Array.Empty<(int, int, int)>();
        var lo = a.Line <= f.Line ? a : f;
        var hi = a.Line <= f.Line ? f : a;
        var ranges = new List<(int, int, int)>();
        for (var li = lo.Line; li <= hi.Line; li++)
        {
            if (li < 0 || li >= _ocrLines.Count) continue;
            var count = _ocrLines[li].Chars.Count;
            if (count == 0) continue;
            int start, end;
            if (li == lo.Line && li == hi.Line)
            {
                start = Math.Min(lo.Char, hi.Char);
                end = Math.Max(lo.Char, hi.Char);
            }
            else if (li == lo.Line)
            {
                start = lo.Char; end = count - 1;
            }
            else if (li == hi.Line)
            {
                start = 0; end = hi.Char;
            }
            else
            {
                start = 0; end = count - 1;
            }
            ranges.Add((li, start, end));
        }
        return ranges.ToArray();
    }

    private bool HasSelection => _selAnchor.HasValue && _selFocus.HasValue;

    /// <summary>按字符框绘制高亮矩形，高亮严丝合缝贴合图上字形。</summary>
    private void UpdateHighlights()
    {
        if (_selectionCanvas == null) return;
        _selectionCanvas.Children.Clear();
        _highlightRects.Clear();
        var (sx, sy) = GetWindowDpiScale();
        foreach (var (line, start, end) in GetSelectedRanges())
        {
            var chars = _ocrLines[line].Chars;
            for (var ci = start; ci <= end && ci < chars.Count; ci++)
            {
                var rect = new Rectangle
                {
                    Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x73, 0x0A, 0x84, 0xFF)),
                    IsHitTestVisible = false,
                    Tag = chars[ci].Bounds,
                };
                _selectionCanvas.Children.Add(rect);
                _highlightRects.Add(rect);
                ApplyPhysicalRect(rect, new System.Drawing.Rectangle(
                    chars[ci].Bounds.X - 1, chars[ci].Bounds.Y,
                    chars[ci].Bounds.Width + 2, chars[ci].Bounds.Height), sx, sy);
            }
        }
    }

    /// <summary>按选中字符在行文本中的 TextIndex 切片，自动包含空格等无框字符。</summary>
    private string GetSelectedText()
    {
        var parts = new List<string>();
        foreach (var (line, start, end) in GetSelectedRanges())
        {
            var ocrLine = _ocrLines[line];
            var chars = ocrLine.Chars;
            if (start >= chars.Count || end >= chars.Count) continue;
            var startIndex = chars[start].TextIndex;
            var endIndex = Math.Min(ocrLine.Text.Length - 1,
                chars[end].TextIndex + chars[end].Text.Length - 1);
            if (endIndex < startIndex) continue;
            parts.Add(ocrLine.Text.Substring(startIndex, endIndex - startIndex + 1));
        }
        return string.Join(Environment.NewLine, parts);
    }

    private void PinMenu_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        MiCopySelectedText.IsEnabled = HasSelection && !string.IsNullOrEmpty(GetSelectedText());
        MiCopyAllText.IsEnabled = _ocrLines.Count > 0;
    }

    private void CopySelectedText_Click(object sender, RoutedEventArgs e)
    {
        TryCopySelectedText();
    }

    private void CopyAllText_Click(object sender, RoutedEventArgs e)
    {
        var text = string.Join(Environment.NewLine, _ocrLines.Select(l => l.Text));
        if (!string.IsNullOrEmpty(text))
            ClipboardHelper.SetText(text);
    }

    private static System.Drawing.Bitmap? ToGdiBitmap(BitmapSource? source)
    {
        if (source == null) return null;
        var converted = source.Format == PixelFormats.Bgr32 || source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 1.0);
        var format = converted.Format == PixelFormats.Bgr32
            ? System.Drawing.Imaging.PixelFormat.Format32bppRgb
            : System.Drawing.Imaging.PixelFormat.Format32bppArgb;
        var bmp = new System.Drawing.Bitmap(converted.PixelWidth, converted.PixelHeight, format);
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly, format);
        try
        {
            converted.CopyPixels(new Int32Rect(0, 0, bmp.Width, bmp.Height),
                data.Scan0, Math.Abs(data.Stride) * bmp.Height, data.Stride);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private void RecognizeTextMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ocrLines = Array.Empty<OcrTextLine>();
        _selAnchor = _selFocus = null;
        BuildTextOverlay(_ocrLines);
        _ = StartSelectableTextOcrAsync(force: true);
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
