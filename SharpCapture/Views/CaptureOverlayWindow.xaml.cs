using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpCapture.Services;
using Button = System.Windows.Controls.Button;
using Canvas = System.Windows.Controls.Canvas;
using Cursors = System.Windows.Input.Cursors;
using WinMessageBox = System.Windows.MessageBox;
using WinButton = System.Windows.MessageBoxButton;
using WinImage = System.Windows.MessageBoxImage;

namespace SharpCapture.Views;

/// <summary>
/// 全屏截图遮罩窗，三阶段交互（参考 SnowShot / Snipaste 的主流截图体验）：
/// 1) Selecting：框选区域，带十字准线、放大镜（坐标+色值）、悬停窗口高亮（单击选整窗）；
///    释放鼠标或单击窗口后进入 Adjust。
/// 2) Adjust：选区可拖动移动、8 个控制点缩放；工具栏已出现，点选工具即进入标注；
///    Enter/双击确认复制，Esc/右键取消，再次在选区外拖动可重新框选。
/// 3) Editing：选区图定格，支持矩形/椭圆/直线/箭头/画笔/高亮/文字/序号/马赛克/模糊 + 撤销/重做。
/// 坐标换算：DIP 与物理像素按整屏比例映射，规避多显示器 DPI 误差。
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    /// <summary>操作请求：贴图 / 翻译（Copy、Save、Cancel 在窗口内处理）</summary>
    public event EventHandler<CaptureActionEventArgs>? ActionRequested;
    public event EventHandler? Cancelled;

    /// <summary>滚动长截图请求：App 负责隐藏遮罩、等待用户手动滚动拼接并弹出预览</summary>
    public event EventHandler<ScrollCaptureRequestEventArgs>? ScrollCaptureRequested;

    /// <summary>打开遮罩前的前台窗口句柄（滚动长截图时作为目标窗口兜底）</summary>
    public IntPtr InitialForegroundWindow { get; set; }

    /// <summary>
    /// 显示遮罩之前预先抓好的整屏位图（App 传入，所有权移交遮罩，Finish 时释放）。
    /// 必须在遮罩显示前抓屏：遮罩自身带 #80000000 半透明暗化层，若等 Loaded 再抓，
    /// 会把暗化层一起截进去，导致贴图/翻译/保存出来的图整体发灰变暗。
    /// </summary>
    public System.Drawing.Bitmap? PreCapturedBitmap { get; set; }

    /// <summary>
    /// 框选完成后直接执行的动作（"Translate" 截屏翻译 / "Ocr" 静默文字识别）；
    /// 为空或 null：普通截图——框选后进入选区调整/标注。
    /// </summary>
    public string? DirectActionOnSelect { get; set; }

    private enum Stage { Selecting, Adjust, Editing }

    private enum DragMode
    {
        None, NewSelect, Move,
        ResizeN, ResizeS, ResizeE, ResizeW,
        ResizeNE, ResizeNW, ResizeSE, ResizeSW
    }

    private Stage _stage = Stage.Selecting;

    private System.Drawing.Bitmap? _fullScreenBitmap;
    private BitmapSource? _backgroundSource;
    private System.Drawing.Rectangle _physicalBounds;
    private System.Windows.Point _startDip;
    private System.Windows.Point _endDip;
    private bool _isSelecting;

    // 选区（调整/标注阶段的当前选区，DIP 坐标；物理坐标由比例换算）
    private System.Windows.Point _selTopLeftDip;
    private double _selWidthDip;
    private double _selHeightDip;

    // 调整拖拽状态
    private DragMode _dragMode = DragMode.None;
    private System.Windows.Point _dragStartDip;
    private double _origLeft, _origTop, _origW, _origH;

    // 悬停窗口（物理像素）与候选列表（Alt / 滚轮穿透切换）
    private System.Drawing.Rectangle? _hoverWindowPhys;
    private WindowCandidate? _hoverCandidate;
    private List<WindowCandidate> _hoverCandidates = new();
    private int _hoverQueryX = int.MinValue;
    private int _hoverQueryY = int.MinValue;
    private int _cycleOffset;
    private int _cycleBaseX = int.MinValue;
    private int _cycleBaseY = int.MinValue;

    // 框选边缘吸附：截图期间窗口位置基本不变，缓存候选窗口列表
    private List<WindowCandidate> _snapWindows = new();
    private const double SnapThresholdDip = 7.0;

    // 放大镜
    private ImageBrush? _magnifierBrush;
    private const double MagnifierImageWidth = 130;
    private const double MagnifierImageHeight = 110;
    private const double MagnifierZoom = 6;
    private const double MagnifierBoxWidth = 140;
    private const double MagnifierBoxHeight = 158;

    // 编辑阶段状态
    private System.Drawing.Bitmap? _workBitmap;
    private readonly List<AnnotationAction> _actions = new();
    private readonly List<AnnotationAction> _redoActions = new();
    private AnnotationAction? _preview;
    private AnnotationAction? _selectedAction; // 当前选中的标注（显示锚点，可拖动调整）
    // 单击按下时的标注快照：若这次单击只是「双击复制」的第一下，双击时撤销它造成的副作用，避免多画出小箭头或拽偏旧标注
    private int _pressActionCount;
    private List<(AnnotationAction Action, int X1, int Y1, int X2, int Y2)>? _pressPositions;
    private AnchorEditMode _anchorEditMode;
    private System.Drawing.Point _anchorDragStartPhys;
    private int _anchorOrigX1, _anchorOrigY1, _anchorOrigX2, _anchorOrigY2;
    private int _anchorOrigTailX, _anchorOrigTailY;
    private AnnotationTool _currentTool = AnnotationTool.Rect;
    private System.Drawing.Color _currentColor = System.Drawing.Color.FromArgb(255, 242, 45, 45);
    private int _thickness = 3;
    private bool _updatingThicknessUi;
    private int _numberSeed;
    private bool _drawing;

    // 智能 UI 元素识别（选择阶段：窗口 / 主区域 / 内容区 / 卡片 / 图表 / 元素）
    private List<UiElementCandidate> _elementChain = new();
    private int _elementIndex = -1;
    private UiElementCandidate? _pressedElement;
    private int _elementQueryX = int.MinValue;
    private int _elementQueryY = int.MinValue;
    private System.Windows.Point _pendingElementQueryDip;
    private bool _hasPendingElementQuery;
    private System.Windows.Threading.DispatcherTimer? _elementHoverTimer;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    /// <summary>从托盘/热键固定区域启动时的初始选区（物理像素）；Loaded 后直接进入调整态（P0-3）</summary>
    public System.Drawing.Rectangle? PresetPhysicalRegion { get; set; }
    private bool _elementDetectionRunning;      // 同一时间只允许一个后台识别任务在跑
    private int _elementDetectionGeneration;    // 结果代次：丢弃过期的异步识别结果
    private System.Threading.CancellationTokenSource? _elementDetectionCts;
    private long _smartTimeoutCooldownUntil;    // 复杂界面超时后的冷却截止时间
    private IntPtr _smartTimeoutHwnd;           // 触发超时的窗口句柄
    private bool _editSelectionResizing; // Editing 阶段正在拖选区 8 个控制点调整裁剪范围
    private System.Windows.Point _textTargetDip;
    // 文字标注：独立字号（DIP）、工具栏与小工具栏颜色高亮同步
    private double _textFontSizeDip = 24;
    private bool _updatingTextUi;
    private Button? _currentTextColorButton;

    // 工具栏拖动与智能停靠（均为相对窗口的 DIP 坐标）
    private bool _toolbarDragging;
    private bool _toolbarManuallyMoved;
    private System.Windows.Point _toolbarDragGrabOffset;

    private enum AnchorEditMode
    {
        None, Start, End, Move, Tail,
        HandleNW = 10, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW
    }

    private Button? _currentToolButton;
    private Button? _currentColorButton;

    private static readonly string[] ToolTags =
    {
        "Rect", "Ellipse", "Line", "Arrow", "Freehand", "Text", "Number", "Mosaic", "Highlight"
    };

    private const double MinSelectionDip = 12;

    public CaptureOverlayWindow()
    {
        InitializeComponent();
        // 关闭整窗 IME：避免中文输入法把 L / 1-9 / Ctrl+Z 等快捷键当作拼音输入吞掉；
        // 文字标注输入框单独开启 IME，保证能输入中文。
        InputMethod.SetIsInputMethodEnabled(this, false);
        InputMethod.SetIsInputMethodEnabled(TextInputBox, true);
        // 读取上次记住的标注粗细，不每次都恢复默认
        SetThickness(AppState.Config?.AnnotationThickness ?? 3, persist: false);
        TextFontSizeBox.Text = ((int)Math.Round(_textFontSizeDip)).ToString();
        ApplyTextInputStyle();

        // 智能元素识别防抖定时器：鼠标停稳约 55ms 后再查询 UIA，避免高速移动时频繁 COM 调用卡顿
        _elementHoverTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(55)
        };
        _elementHoverTimer.Tick += (_, _) =>
        {
            _elementHoverTimer!.Stop();
            if (!_hasPendingElementQuery) return;
            _hasPendingElementQuery = false;
            RequestSmartElementDetection(_pendingElementQueryDip);
        };
    }

    // ==================== 阶段一：加载与框选 ====================

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var vb = System.Windows.Forms.SystemInformation.VirtualScreen;
        _physicalBounds = new System.Drawing.Rectangle(vb.X, vb.Y, vb.Width, vb.Height);

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var toDip = source.CompositionTarget.TransformFromDevice;
            var topLeft = toDip.Transform(new System.Windows.Point(vb.X, vb.Y));
            var bottomRight = toDip.Transform(new System.Windows.Point(vb.X + vb.Width, vb.Y + vb.Height));
            Left = topLeft.X;
            Top = topLeft.Y;
            Width = bottomRight.X - topLeft.X;
            Height = bottomRight.Y - topLeft.Y;
        }
        else
        {
            Left = vb.X;
            Top = vb.Y;
            Width = vb.Width;
            Height = vb.Height;
        }

        // 优先使用显示遮罩前抓好的整屏图（避免把遮罩的暗化层截进去）
        _fullScreenBitmap = PreCapturedBitmap ?? ScreenCaptureService.CaptureRegion(vb.X, vb.Y, vb.Width, vb.Height);
        PreCapturedBitmap = null;
        _backgroundSource = ScreenCaptureService.ToBitmapSource(_fullScreenBitmap);
        BackgroundImage.Source = _backgroundSource;
        BackgroundImage.Width = Width;
        BackgroundImage.Height = Height;

        // 初始没有选区：四块暗化矩形覆盖整屏
        UpdateLayout();
        UpdateDimHole(0, 0, 0, 0);

        _magnifierBrush = new ImageBrush(_backgroundSource)
        {
            Stretch = Stretch.Fill,
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox
        };
        MagnifierImage.Fill = _magnifierBrush;

        // 缓存当前可见窗口列表，用于框选时边缘智能吸附
        _snapWindows = WindowDetector.GetVisibleWindows(_physicalBounds);

        // 从托盘/固定区域预设启动：直接按预设区域进入调整态，省去重新框选（P0-3）
        if (PresetPhysicalRegion is { } preset && preset.Width > 2 && preset.Height > 2 &&
            System.Drawing.Rectangle.Intersect(preset, _physicalBounds).Width > 2)
        {
            EnterAdjustFromPhysical(preset);
        }

        Activate();
        Focus();
    }

    private void StartSelectionDrag(System.Windows.Point p)
    {
        _stage = Stage.Selecting;
        _dragMode = DragMode.None;
        _actions.Clear();
        _redoActions.Clear();
        _preview = null;
        _selectedAction = null;
        _anchorEditMode = AnchorEditMode.None;
        _drawing = false;
        _isSelecting = true;
        _startDip = p;
        _endDip = p;

        _toolbarDragging = false;
        _toolbarManuallyMoved = false;
        if (ToolBar.IsMouseCaptured) ToolBar.ReleaseMouseCapture();
        ToolBar.Visibility = Visibility.Collapsed;
        TextOptionsBar.Visibility = Visibility.Collapsed;
        ShapePanel.Visibility = Visibility.Collapsed;
        TextInputBox.Visibility = Visibility.Collapsed;
        SetHandlesVisible(false);
        EditImage.Visibility = Visibility.Collapsed;
        EditBorder.Visibility = Visibility.Collapsed;
        WindowHighlight.Visibility = Visibility.Collapsed;
        WindowHighlightTip.Visibility = Visibility.Collapsed;
        StopSmartElementHoverTimer();
        CancelSmartElementDetection();
        ElementHighlight.Visibility = Visibility.Collapsed;
        ElementSizeTip.Visibility = Visibility.Collapsed;
        LevelBreadcrumb.Visibility = Visibility.Collapsed;
        // 注意：这里不能清掉 _hoverWindowPhys / 缓存坐标——单击选窗依赖按下时命中的窗口，
        // 清掉会导致鼠标没移动的单击取不到悬停窗口而被当成取消。

        SelectionRectangle.Visibility = Visibility.Visible;
        SizeTip.Visibility = Visibility.Visible;
        SetSelectionVisual(p.X, p.Y, 0, 0);
        UpdateMagnifier(p);
        UpdateCrosshair(p);
        Cursor = Cursors.Cross;
        CaptureMouse();
    }

    // ==================== 鼠标事件入口 ====================

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsAncestor(ToolBar, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(TextOptionsBar, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(ShapePanel, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(TextInputBox, e.OriginalSource as DependencyObject)) return;

        // 点击画布时把键盘焦点从工具栏按钮/粗细/字号输入框收回窗口，
        // 避免之后按 Enter、Ctrl+S、数字键等被残留焦点的控件吞掉
        Focus();

        if (_stage == Stage.Editing)
        {
            HandleEditMouseDown(e);
            return;
        }

        var p = e.GetPosition(this);

        if (_stage == Stage.Adjust)
        {
            // 双击选区内：确认并复制（等价 Enter）
            if (e.ClickCount == 2 && InsideSelection(p))
            {
                ConfirmAction();
                return;
            }
            var mode = HitTestHandle(p);
            if (mode != DragMode.None)
            {
                BeginAdjustDrag(mode, p);
                return;
            }
            if (InsideSelection(p))
            {
                BeginAdjustDrag(DragMode.Move, p);
                return;
            }
            // 选区外拖动：重新框选
            StartSelectionDrag(p);
            return;
        }

        // Selecting：记录按下的位置，同时刷新悬停窗口（鼠标没动直接点击也能命中窗口）
        UpdateWindowHover(p);
        // 只在当前鼠标点已有识别结果时记录按下的 UI 元素；不在点击时同步跑 UIA，
        // 避免对大表格等复杂界面强制枚举导致界面卡死。没有结果时退回整窗选择。
        StopSmartElementHoverTimer();
        var physNow = DipToPhysicalPoint(p);
        var chainMatchesPoint = _elementChain.Count >= 2 &&
            physNow.X == _elementQueryX && physNow.Y == _elementQueryY &&
            _elementIndex >= 0 && _elementIndex < _elementChain.Count;
        _pressedElement = chainMatchesPoint ? _elementChain[_elementIndex] : null;
        StartSelectionDrag(p);
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_stage == Stage.Adjust)
        {
            // 选定后右键：取消当前选区，回到初选态重新选择元素/区域
            e.Handled = true;
            ResetSelectionToSelecting();
            return;
        }
        if (_stage == Stage.Selecting)
        {
            e.Handled = true;
            OnCancelled();
        }
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 鼠标悬停工具栏时不要改写窗口级光标，让工具栏自身的箭头/手型/文本光标生效
        if (!_drawing && !_editSelectionResizing && _anchorEditMode == AnchorEditMode.None &&
            (IsAncestor(ToolBar, e.OriginalSource as DependencyObject) ||
             IsAncestor(TextOptionsBar, e.OriginalSource as DependencyObject) ||
             IsAncestor(ShapePanel, e.OriginalSource as DependencyObject)))
            return;

        var p = e.GetPosition(this);

        if (_stage == Stage.Editing)
        {
            HandleEditMouseMove(e);
            return;
        }

        if (_stage == Stage.Adjust)
        {
            HandleAdjustMouseMove(p);
            return;
        }

        // Selecting
        if (_isSelecting)
        {
            _endDip = p;
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            if (shift || alt)
            {
                // Shift=锁定正方形；Alt=以起点为中心对称扩散；二者同时=居中正方形
                var (fl, ft, fw, fh) = ComputeFreeSelection(_startDip, p, shift, alt);
                SetSelectionVisual(fl, ft, fw, fh);
                WindowHighlight.Visibility = Visibility.Collapsed;
                WindowHighlightTip.Visibility = Visibility.Collapsed;
            }
            else
            {
                var (left, top, width, height, snapped) = ComputeSnappedSelection(_startDip, p, false);
                SetSelectionVisual(left, top, width, height);
                ApplySnapHighlight(snapped, false);
            }
            UpdateMagnifier(p);
            UpdateCrosshair(p);
            return;
        }

        UpdateCrosshair(p);
        UpdateMagnifier(p);
        UpdateWindowHover(p);
        // 智能元素高亮仍在显示时，避免旧的整窗高亮与元素高亮短暂叠加
        if (ElementHighlight.Visibility == Visibility.Visible)
        {
            WindowHighlight.Visibility = Visibility.Collapsed;
            WindowHighlightTip.Visibility = Visibility.Collapsed;
        }
        QueueSmartElementHover(p);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_stage == Stage.Editing)
        {
            HandleEditMouseUp(e);
            return;
        }

        var p = e.GetPosition(this);

        if (_stage == Stage.Adjust)
        {
            if (_dragMode != DragMode.None)
            {
                _dragMode = DragMode.None;
                ReleaseMouseCapture();
                UpdateHandles();
                PositionToolbar();
                UpdateAdjustCursor(p);
            }
            return;
        }

        if (!_isSelecting) return;
        _isSelecting = false;
        ReleaseMouseCapture();
        _endDip = p;

        // 几乎没拖动 → 视为单击：优先选中当前智能识别的 UI 元素，其次整窗，否则取消
        // 注意用原始拖动距离判定，避免边缘吸附把「没拖动」凑成有效宽高
        if (Math.Abs(_endDip.X - _startDip.X) < 3 || Math.Abs(_endDip.Y - _startDip.Y) < 3)
        {
            UpdateWindowHover(p);
            if (_pressedElement != null)
            {
                var bounds = _pressedElement.Bounds;
                _pressedElement = null;
                EnterAdjustFromPhysical(bounds);
                return;
            }
            _pressedElement = null;
            if (_hoverWindowPhys is System.Drawing.Rectangle hw)
            {
                EnterAdjustFromPhysical(hw);
                return;
            }
            OnCancelled();
            return;
        }
        _pressedElement = null;

        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        double left, top, w, h;
        if (shift || alt)
        {
            (left, top, w, h) = ComputeFreeSelection(_startDip, p, shift, alt);
        }
        else
        {
            (left, top, w, h, _) = ComputeSnappedSelection(_startDip, p, false);
        }
        var phys = DipRectToPhysical(left, top, w, h);
        if (phys.Width < 2 || phys.Height < 2)
        {
            OnCancelled();
            return;
        }

        if (!string.IsNullOrEmpty(DirectActionOnSelect))
        {
            EnterDirectAction(phys, DirectActionOnSelect);
            return;
        }
        EnterAdjustFromPhysical(phys);
    }

    /// <summary>
    /// 热键直通动作：框选完成即裁剪并执行，不进入标注工具栏。
    /// Translate=截屏翻译；Ocr=文字识别；OcrCopy=文字识别后复制；Pin=贴图；
    /// Copy=复制到剪贴板；Save=保存为文件；Scroll=直接进入滚动长截图。
    /// </summary>
    private void EnterDirectAction(System.Drawing.Rectangle phys, string action)
    {
        if (action == "Scroll")
        {
            // 先按选区进入调整态（建立选区物理范围与 UI），再立即触发滚动长截图流程
            EnterAdjustFromPhysical(phys);
            RequestScrollCapture();
            return;
        }

        var crop = new System.Drawing.Rectangle(phys.X - _physicalBounds.X, phys.Y - _physicalBounds.Y, phys.Width, phys.Height);
        _workBitmap = _fullScreenBitmap!.Clone(crop, _fullScreenBitmap.PixelFormat);

        switch (action)
        {
            case "Copy":
                CopyToClipboardAndFinish();
                return;
            case "Save":
                SaveResult();
                if (IsVisible) Finish(); // 取消保存对话框时直接关闭遮罩，不留空选区
                return;
            default:
                var result = BuildResult();
                ActionRequested?.Invoke(this, new CaptureActionEventArgs(action, result, phys));
                Finish();
                return;
        }
    }

    // ==================== 阶段二：选区调整 ====================

    private void EnterAdjustFromPhysical(System.Drawing.Rectangle phys)
    {
        var tl = PhysicalToDip(phys.Left, phys.Top);
        var br = PhysicalToDip(phys.Right, phys.Bottom);
        EnterAdjust(tl.X, tl.Y, br.X - tl.X, br.Y - tl.Y);
    }

    private void EnterAdjust(double left, double top, double width, double height)
    {
        // 钳制到整屏范围内，最小 12 DIP；对齐整数 DIP，保证选区底图 1:1 显示不产生亚像素模糊
        left = Math.Round(Math.Clamp(left, 0, Math.Max(0, ActualWidth - MinSelectionDip)));
        top = Math.Round(Math.Clamp(top, 0, Math.Max(0, ActualHeight - MinSelectionDip)));
        width = Math.Clamp(Math.Round(width), MinSelectionDip, ActualWidth - left);
        height = Math.Clamp(Math.Round(height), MinSelectionDip, ActualHeight - top);

        _selTopLeftDip = new System.Windows.Point(left, top);
        _selWidthDip = width;
        _selHeightDip = height;

        _stage = Stage.Adjust;
        _dragMode = DragMode.None;
        _isSelecting = false;
        _actions.Clear();
        _redoActions.Clear();
        _preview = null;
        _selectedAction = null;
        _anchorEditMode = AnchorEditMode.None;
        _numberSeed = 0;
        _workBitmap?.Dispose();
        _workBitmap = null;

        _hoverWindowPhys = null;
        WindowHighlight.Visibility = Visibility.Collapsed;
        WindowHighlightTip.Visibility = Visibility.Collapsed;
        StopSmartElementHoverTimer();
        CancelSmartElementDetection();
        _pressedElement = null;
        _elementChain = new List<UiElementCandidate>();
        _elementIndex = -1;
        _elementQueryX = int.MinValue;
        _elementQueryY = int.MinValue;
        ElementHighlight.Visibility = Visibility.Collapsed;
        ElementSizeTip.Visibility = Visibility.Collapsed;
        LevelBreadcrumb.Visibility = Visibility.Collapsed;
        HideCrosshair();
        HideMagnifier();

        SelectionRectangle.Visibility = Visibility.Visible;
        SizeTip.Visibility = Visibility.Visible;
        EditImage.Visibility = Visibility.Collapsed;
        EditBorder.Visibility = Visibility.Collapsed;
        TextInputBox.Visibility = Visibility.Collapsed;

        SetSelectionVisual(left, top, width, height);
        SetHandlesVisible(true);
        UpdateHandles();

        // 清掉工具高亮：此时尚未选定标注工具
        if (_currentToolButton != null)
        {
            _currentToolButton.Background = System.Windows.Media.Brushes.Transparent;
            _currentToolButton = null;
        }

        // 新框选的选区：恢复智能停靠；同一次截图内手动拖过工具栏后则保持用户放置的位置
        _toolbarManuallyMoved = false;
        ToolBar.Visibility = Visibility.Visible;
        PositionToolbar();
        Cursor = Cursors.SizeAll;
    }

    private void BeginAdjustDrag(DragMode mode, System.Windows.Point p)
    {
        _dragMode = mode;
        _dragStartDip = p;
        _origLeft = _selTopLeftDip.X;
        _origTop = _selTopLeftDip.Y;
        _origW = _selWidthDip;
        _origH = _selHeightDip;
        Cursor = CursorForMode(mode);
        CaptureMouse();
    }

    private void HandleAdjustMouseMove(System.Windows.Point p)
    {
        if (_dragMode == DragMode.None)
        {
            UpdateAdjustCursor(p);
            return;
        }

        ComputeAdjustedSelection(p, out var left, out var top, out var width, out var height);
        _selTopLeftDip = new System.Windows.Point(left, top);
        _selWidthDip = width;
        _selHeightDip = height;
        SetSelectionVisual(left, top, width, height);
        UpdateHandles();
    }

    /// <summary>按当前拖拽模式计算调整后的选区（DIP，对齐整数，Adjust 与 Editing 共用）</summary>
    private void ComputeAdjustedSelection(System.Windows.Point p,
        out double left, out double top, out double width, out double height)
    {
        var dx = p.X - _dragStartDip.X;
        var dy = p.Y - _dragStartDip.Y;
        double l = _origLeft, t = _origTop, r = _origLeft + _origW, b = _origTop + _origH;
        const double min = MinSelectionDip;

        switch (_dragMode)
        {
            case DragMode.Move:
                var nl = Math.Clamp(_origLeft + dx, 0, Math.Max(0, ActualWidth - _origW));
                var nt = Math.Clamp(_origTop + dy, 0, Math.Max(0, ActualHeight - _origH));
                l = nl; t = nt; r = nl + _origW; b = nt + _origH;
                break;
            case DragMode.ResizeN:
                t = Math.Clamp(_origTop + dy, 0, b - min);
                break;
            case DragMode.ResizeS:
                b = Math.Clamp(_origTop + _origH + dy, t + min, ActualHeight);
                break;
            case DragMode.ResizeW:
                l = Math.Clamp(_origLeft + dx, 0, r - min);
                break;
            case DragMode.ResizeE:
                r = Math.Clamp(_origLeft + _origW + dx, l + min, ActualWidth);
                break;
            case DragMode.ResizeNW:
                l = Math.Clamp(_origLeft + dx, 0, r - min);
                t = Math.Clamp(_origTop + dy, 0, b - min);
                break;
            case DragMode.ResizeNE:
                r = Math.Clamp(_origLeft + _origW + dx, l + min, ActualWidth);
                t = Math.Clamp(_origTop + dy, 0, b - min);
                break;
            case DragMode.ResizeSW:
                l = Math.Clamp(_origLeft + dx, 0, r - min);
                b = Math.Clamp(_origTop + _origH + dy, t + min, ActualHeight);
                break;
            case DragMode.ResizeSE:
                r = Math.Clamp(_origLeft + _origW + dx, l + min, ActualWidth);
                b = Math.Clamp(_origTop + _origH + dy, t + min, ActualHeight);
                break;
        }

        if (_dragMode != DragMode.Move)
            ApplyResizeModifiers(_dragMode, ref l, ref t, ref r, ref b);

        // 对齐整数 DIP（100% 缩放时 1 DIP = 1 物理像素）：避免选区/底图落在半像素上被重采样发糊
        l = Math.Round(l);
        t = Math.Round(t);
        r = Math.Round(r);
        b = Math.Round(b);
        left = l;
        top = t;
        width = Math.Max(min, r - l);
        height = Math.Max(min, b - t);
    }

    /// <summary>
    /// 调整选区（拖控制点）时应用修饰键：
    /// Shift = 锁定正方形（角点以对角为锚点，边中点以对边为锚点并保持另一轴居中）；
    /// Alt = 以选区中心对称扩散 / 收缩（四周对称调整）。两者可同时使用。
    /// </summary>
    private void ApplyResizeModifiers(DragMode mode, ref double l, ref double t, ref double r, ref double b)
    {
        if (mode == DragMode.Move) return;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        if (!shift && !alt) return;

        var aw = Math.Max(1, ActualWidth);
        var ah = Math.Max(1, ActualHeight);
        const double min = MinSelectionDip;
        var origL = _origLeft;
        var origT = _origTop;
        var origR = _origLeft + _origW;
        var origB = _origTop + _origH;
        var cx = (origL + origR) / 2;
        var cy = (origT + origB) / 2;

        if (alt)
        {
            // Alt：保持中心不变，按拖动的位移向四周对称缩放
            var halfW = _origW / 2;
            var halfH = _origH / 2;
            switch (mode)
            {
                case DragMode.ResizeE: halfW += r - origR; break;
                case DragMode.ResizeW: halfW += origL - l; break;
                case DragMode.ResizeS: halfH += b - origB; break;
                case DragMode.ResizeN: halfH += origT - t; break;
                case DragMode.ResizeNE: halfW += r - origR; halfH += origT - t; break;
                case DragMode.ResizeNW: halfW += origL - l; halfH += origT - t; break;
                case DragMode.ResizeSE: halfW += r - origR; halfH += b - origB; break;
                case DragMode.ResizeSW: halfW += origL - l; halfH += b - origB; break;
            }
            halfW = Math.Clamp(halfW, min / 2, Math.Min(cx, aw - cx));
            halfH = Math.Clamp(halfH, min / 2, Math.Min(cy, ah - cy));
            if (shift)
            {
                var half = Math.Max(halfW, halfH);
                half = Math.Min(half, Math.Min(Math.Min(cx, aw - cx), Math.Min(cy, ah - cy)));
                halfW = halfH = Math.Max(min / 2, half);
            }
            l = cx - halfW;
            r = cx + halfW;
            t = cy - halfH;
            b = cy + halfH;
            return;
        }

        // 仅 Shift：锁定正方形
        if (mode is DragMode.ResizeNW or DragMode.ResizeNE or DragMode.ResizeSW or DragMode.ResizeSE)
        {
            double ax, ay, px, py;
            switch (mode)
            {
                case DragMode.ResizeNW: ax = origR; ay = origB; px = l; py = t; break;
                case DragMode.ResizeNE: ax = origL; ay = origB; px = r; py = t; break;
                case DragMode.ResizeSW: ax = origR; ay = origT; px = l; py = b; break;
                default: ax = origL; ay = origT; px = r; py = b; break;
            }
            var dx = px - ax;
            var dy = py - ay;
            var dirX = dx >= 0 ? 1 : -1;
            var dirY = dy >= 0 ? 1 : -1;
            var maxX = dirX > 0 ? aw - ax : ax;
            var maxY = dirY > 0 ? ah - ay : ay;
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            side = Math.Min(side, Math.Min(maxX, maxY));
            side = Math.Max(side, min);
            var nx = ax + dirX * side;
            var ny = ay + dirY * side;
            l = Math.Min(ax, nx);
            r = Math.Max(ax, nx);
            t = Math.Min(ay, ny);
            b = Math.Max(ay, ny);
            return;
        }

        if (mode is DragMode.ResizeE or DragMode.ResizeW)
        {
            var w = mode == DragMode.ResizeE ? r - origL : origR - l;
            w = Math.Clamp(w, min, aw);
            var maxHalf = Math.Min(cy, ah - cy);
            var h = Math.Min(w, maxHalf * 2);
            w = h;
            if (mode == DragMode.ResizeE) { l = origL; r = l + w; }
            else { r = origR; l = r - w; }
            t = cy - h / 2;
            b = cy + h / 2;
            return;
        }

        if (mode is DragMode.ResizeN or DragMode.ResizeS)
        {
            var h = mode == DragMode.ResizeS ? b - origT : origB - t;
            h = Math.Clamp(h, min, ah);
            var maxHalf = Math.Min(cx, aw - cx);
            var w = Math.Min(h, maxHalf * 2);
            h = w;
            if (mode == DragMode.ResizeS) { t = origT; b = t + h; }
            else { b = origB; t = b - h; }
            l = cx - w / 2;
            r = cx + w / 2;
        }
    }

    private void UpdateAdjustCursor(System.Windows.Point p)
    {
        if (_stage != Stage.Adjust) return;
        var mode = HitTestHandle(p);
        if (mode == DragMode.None && InsideSelection(p)) mode = DragMode.Move;
        Cursor = CursorForMode(mode);
    }

    private static System.Windows.Input.Cursor CursorForMode(DragMode mode) => mode switch
    {
        DragMode.Move => Cursors.SizeAll,
        DragMode.ResizeN or DragMode.ResizeS => Cursors.SizeNS,
        DragMode.ResizeE or DragMode.ResizeW => Cursors.SizeWE,
        DragMode.ResizeNE or DragMode.ResizeSW => Cursors.SizeNESW,
        DragMode.ResizeNW or DragMode.ResizeSE => Cursors.SizeNWSE,
        _ => Cursors.Cross
    };

    private bool InsideSelection(System.Windows.Point p) =>
        p.X >= _selTopLeftDip.X && p.X <= _selTopLeftDip.X + _selWidthDip &&
        p.Y >= _selTopLeftDip.Y && p.Y <= _selTopLeftDip.Y + _selHeightDip;

    private DragMode HitTestHandle(System.Windows.Point p)
    {
        const double tol = 8;
        var l = _selTopLeftDip.X;
        var t = _selTopLeftDip.Y;
        var r = l + _selWidthDip;
        var b = t + _selHeightDip;

        var nearL = Math.Abs(p.X - l) <= tol;
        var nearR = Math.Abs(p.X - r) <= tol;
        var nearT = Math.Abs(p.Y - t) <= tol;
        var nearB = Math.Abs(p.Y - b) <= tol;
        var inX = p.X >= l - tol && p.X <= r + tol;
        var inY = p.Y >= t - tol && p.Y <= b + tol;

        if (nearL && nearT) return DragMode.ResizeNW;
        if (nearR && nearT) return DragMode.ResizeNE;
        if (nearL && nearB) return DragMode.ResizeSW;
        if (nearR && nearB) return DragMode.ResizeSE;
        if (nearT && inX) return DragMode.ResizeN;
        if (nearB && inX) return DragMode.ResizeS;
        if (nearL && inY) return DragMode.ResizeW;
        if (nearR && inY) return DragMode.ResizeE;
        return DragMode.None;
    }

    private void SetHandlesVisible(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        HandleNW.Visibility = v;
        HandleN.Visibility = v;
        HandleNE.Visibility = v;
        HandleW.Visibility = v;
        HandleE.Visibility = v;
        HandleSW.Visibility = v;
        HandleS.Visibility = v;
        HandleSE.Visibility = v;
    }

    private void UpdateHandles()
    {
        if (_stage is not (Stage.Adjust or Stage.Editing)) return;
        var l = _selTopLeftDip.X;
        var t = _selTopLeftDip.Y;
        var r = l + _selWidthDip;
        var b = t + _selHeightDip;
        var cx = (l + r) / 2;
        var cy = (t + b) / 2;

        PositionHandle(HandleNW, l, t);
        PositionHandle(HandleN, cx, t);
        PositionHandle(HandleNE, r, t);
        PositionHandle(HandleW, l, cy);
        PositionHandle(HandleE, r, cy);
        PositionHandle(HandleSW, l, b);
        PositionHandle(HandleS, cx, b);
        PositionHandle(HandleSE, r, b);
    }

    private static void PositionHandle(System.Windows.Shapes.Rectangle handle, double centerX, double centerY)
    {
        const double size = 8;
        Canvas.SetLeft(handle, centerX - size / 2);
        Canvas.SetTop(handle, centerY - size / 2);
    }

    // ==================== 坐标换算与选区可视化 ====================

    /// <summary>DIP 选区 → 物理像素矩形（整屏坐标系，含多屏负坐标）</summary>
    private System.Drawing.Rectangle DipRectToPhysical(double left, double top, double width, double height)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _physicalBounds.Width <= 0 || _physicalBounds.Height <= 0)
            return System.Drawing.Rectangle.Empty;

        var bounds = _physicalBounds;
        var x = bounds.X + (int)Math.Round(left / ActualWidth * bounds.Width);
        var y = bounds.Y + (int)Math.Round(top / ActualHeight * bounds.Height);
        var r = bounds.X + (int)Math.Round((left + width) / ActualWidth * bounds.Width);
        var b = bounds.Y + (int)Math.Round((top + height) / ActualHeight * bounds.Height);

        x = Math.Clamp(x, bounds.Left, bounds.Right);
        y = Math.Clamp(y, bounds.Top, bounds.Bottom);
        r = Math.Clamp(r, x, bounds.Right);
        b = Math.Clamp(b, y, bounds.Bottom);
        return System.Drawing.Rectangle.FromLTRB(x, y, r, b);
    }

    private System.Drawing.Rectangle GetSelectionPhysicalRect() =>
        DipRectToPhysical(_selTopLeftDip.X, _selTopLeftDip.Y, _selWidthDip, _selHeightDip);

    private System.Drawing.Point DipToPhysicalPoint(System.Windows.Point dip)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _physicalBounds.Width <= 0 || _physicalBounds.Height <= 0)
            return new System.Drawing.Point(_physicalBounds.X, _physicalBounds.Y);
        var x = _physicalBounds.X + (int)Math.Round(dip.X / ActualWidth * _physicalBounds.Width);
        var y = _physicalBounds.Y + (int)Math.Round(dip.Y / ActualHeight * _physicalBounds.Height);
        return new System.Drawing.Point(x, y);
    }

    private System.Windows.Point PhysicalToDip(int px, int py)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _physicalBounds.Width <= 0 || _physicalBounds.Height <= 0)
            return new System.Windows.Point(0, 0);
        return new System.Windows.Point(
            (px - _physicalBounds.X) * ActualWidth / _physicalBounds.Width,
            (py - _physicalBounds.Y) * ActualHeight / _physicalBounds.Height);
    }

    /// <summary>
    /// 按 DIP 矩形刷新选区框、选区外暗化「洞口」与尺寸提示。
    /// 选区里不填任何图像画刷（ImageBrush 相对 Viewbox 会触发重采样、画面发糊），
    /// 而是由四块暗化矩形围出洞口，直接露出底下 1:1 显示的底图原图。
    /// 所有坐标对齐到整数 DIP，避免亚像素偏移导致底图/编辑图被插值。
    /// </summary>
    private void SetSelectionVisual(double left, double top, double width, double height)
    {
        left = Math.Round(left);
        top = Math.Round(top);
        width = Math.Max(0, Math.Round(width));
        height = Math.Max(0, Math.Round(height));

        SelectionRectangle.Margin = new Thickness(left, top, 0, 0);
        SelectionRectangle.Width = width;
        SelectionRectangle.Height = height;

        UpdateDimHole(left, top, width, height);

        SizeTip.Margin = new Thickness(left, Math.Max(0, top - 26), 0, 0);
        var phys = DipRectToPhysical(left, top, width, height);
        SizeTipText.Text = $"{phys.Width} × {phys.Height}";
    }

    /// <summary>更新「选区外暗化」四块矩形，使选区区域成为透明洞口，露出下方原图</summary>
    private void UpdateDimHole(double left, double top, double width, double height)
    {
        var aw = ActualWidth > 0 ? ActualWidth : Width;
        var ah = ActualHeight > 0 ? ActualHeight : Height;
        if (aw <= 0 || ah <= 0) return;

        var l = Math.Clamp(Math.Round(left), 0, aw);
        var t = Math.Clamp(Math.Round(top), 0, ah);
        var r = Math.Clamp(Math.Round(left + width), l, aw);
        var b = Math.Clamp(Math.Round(top + height), t, ah);

        SetRectBounds(DimTop, 0, 0, aw, t);
        SetRectBounds(DimBottom, 0, b, aw, ah - b);
        SetRectBounds(DimLeft, 0, t, l, b - t);
        SetRectBounds(DimRight, r, t, aw - r, b - t);
    }

    private static void SetRectBounds(FrameworkElement rect, double left, double top, double width, double height)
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

    // ==================== 十字准线 / 放大镜 / 窗口悬停 ====================

    private void UpdateCrosshair(System.Windows.Point p)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        CrossH.X1 = 0;
        CrossH.X2 = ActualWidth;
        CrossH.Y1 = CrossH.Y2 = p.Y;
        CrossV.Y1 = 0;
        CrossV.Y2 = ActualHeight;
        CrossV.X1 = CrossV.X2 = p.X;
        CrossH.Visibility = Visibility.Visible;
        CrossV.Visibility = Visibility.Visible;
    }

    private void HideCrosshair()
    {
        CrossH.Visibility = Visibility.Collapsed;
        CrossV.Visibility = Visibility.Collapsed;
    }

    private void UpdateMagnifier(System.Windows.Point p)
    {
        if (_fullScreenBitmap == null || _magnifierBrush == null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        Magnifier.Visibility = Visibility.Visible;

        // 以光标为中心取一小块区域，放大到 130x110 显示
        var halfW = MagnifierImageWidth / (2 * MagnifierZoom) / ActualWidth;
        var halfH = MagnifierImageHeight / (2 * MagnifierZoom) / ActualHeight;
        var cx = p.X / ActualWidth;
        var cy = p.Y / ActualHeight;
        var vbLeft = Math.Max(0, Math.Min(1 - halfW * 2, cx - halfW));
        var vbTop = Math.Max(0, Math.Min(1 - halfH * 2, cy - halfH));
        _magnifierBrush.Viewbox = new Rect(vbLeft, vbTop, Math.Max(0.0001, halfW * 2), Math.Max(0.0001, halfH * 2));

        var phys = DipToPhysicalPoint(p);
        var bx = Math.Clamp(phys.X - _physicalBounds.X, 0, _fullScreenBitmap.Width - 1);
        var by = Math.Clamp(phys.Y - _physicalBounds.Y, 0, _fullScreenBitmap.Height - 1);
        var c = _fullScreenBitmap.GetPixel(bx, by);
        MagnifierInfo.Text = $"{phys.X},{phys.Y}  #{c.R:X2}{c.G:X2}{c.B:X2}";

        var lx = p.X + 18;
        var ly = p.Y + 18;
        if (lx + MagnifierBoxWidth > ActualWidth) lx = p.X - MagnifierBoxWidth - 12;
        if (ly + MagnifierBoxHeight > ActualHeight) ly = p.Y - MagnifierBoxHeight - 12;
        Canvas.SetLeft(Magnifier, Math.Max(0, lx));
        Canvas.SetTop(Magnifier, Math.Max(0, ly));
    }

    private void HideMagnifier()
    {
        Magnifier.Visibility = Visibility.Collapsed;
    }

    private void UpdateWindowHover(System.Windows.Point dip)
    {
        if (_stage != Stage.Selecting || _physicalBounds.Width <= 0 || ActualWidth <= 0) return;
        var phys = DipToPhysicalPoint(dip);
        // 按住 Alt 时自动穿透一层，松开恢复；滚轮在无元素层级时持久切换重叠窗口
        var effectiveOffset = (Keyboard.Modifiers & ModifierKeys.Alt) != 0
            ? Math.Max(1, _cycleOffset) : _cycleOffset;

        if (_hoverCandidates.Count > 0 && Math.Abs(phys.X - _hoverQueryX) < 2 && Math.Abs(phys.Y - _hoverQueryY) < 2)
        {
            if (effectiveOffset != 0)
                ApplyHoverCandidate(effectiveOffset);
            else
                ApplyHoverVisual();
            return;
        }

        // 鼠标换到别处时重置滚轮穿透偏移，避免跨区域仍停留在下层窗口
        if (_cycleBaseX != int.MinValue)
        {
            var dx = phys.X - _cycleBaseX;
            var dy = phys.Y - _cycleBaseY;
            if (dx * dx + dy * dy > 32 * 32)
            {
                _cycleOffset = 0;
                _cycleBaseX = phys.X;
                _cycleBaseY = phys.Y;
            }
        }
        else
        {
            _cycleBaseX = phys.X;
            _cycleBaseY = phys.Y;
        }

        _hoverQueryX = phys.X;
        _hoverQueryY = phys.Y;
        _hoverCandidates = WindowDetector.GetCandidatesAt(phys.X, phys.Y);
        ApplyHoverCandidate(effectiveOffset);
    }

    private void ApplyHoverCandidate(int offset)
    {
        if (_hoverCandidates.Count == 0)
        {
            _hoverCandidate = null;
            _hoverWindowPhys = null;
            ApplyHoverVisual();
            return;
        }
        var idx = Math.Clamp(offset, 0, _hoverCandidates.Count - 1);
        _hoverCandidate = _hoverCandidates[idx];
        _hoverWindowPhys = _hoverCandidate.Bounds;
        ApplyHoverVisual();
    }

    /// <summary>Alt 穿透切换鼠标下重叠的窗口（滚轮在无元素层级时回退到此逻辑）</summary>
    private void CycleWindowHover(int delta)
    {
        if (_stage != Stage.Selecting || _physicalBounds.Width <= 0 || ActualWidth <= 0) return;
        var phys = DipToPhysicalPoint(Mouse.GetPosition(this));
        if (_hoverQueryX == int.MinValue || _hoverCandidates.Count == 0 ||
            Math.Abs(phys.X - _hoverQueryX) > 2 || Math.Abs(phys.Y - _hoverQueryY) > 2)
        {
            _hoverCandidates = WindowDetector.GetCandidatesAt(phys.X, phys.Y);
            _hoverQueryX = phys.X;
            _hoverQueryY = phys.Y;
            _cycleBaseX = phys.X;
            _cycleBaseY = phys.Y;
        }
        if (_hoverCandidates.Count == 0) return;
        _cycleOffset = Math.Clamp(_cycleOffset + delta, 0, _hoverCandidates.Count - 1);
        ApplyHoverCandidate(_cycleOffset);
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_stage != Stage.Selecting || _isSelecting) return;
        if (IsAncestor(ToolBar, e.OriginalSource as DependencyObject)) return;
        e.Handled = true;

        // 若当前点尚未完成智能元素识别（防抖未触发 / 鼠标刚移动），异步发起识别；
        // 本次滚轮先按已有结果 / 重叠窗口处理，绝不阻塞 UI 线程
        var dip = Mouse.GetPosition(this);
        var phys = DipToPhysicalPoint(dip);
        if (_elementChain.Count == 0 || phys.X != _elementQueryX || phys.Y != _elementQueryY)
        {
            StopSmartElementHoverTimer();
            RequestSmartElementDetection(dip);
        }

        // 滚轮 ↑ 上一级（父层级），↓ 下一级（子层级）；没有元素层级链时退回切换重叠窗口
        if (CycleSmartElementLevel(e.Delta > 0 ? -1 : 1)) return;
        CycleWindowHover(e.Delta < 0 ? 1 : -1);
    }

    // ==================== 智能 UI 元素识别（选择阶段） ====================

    /// <summary>鼠标移动时排入一次延迟识别，避免高速移动时频繁查询 UIA 造成卡顿</summary>
    private void QueueSmartElementHover(System.Windows.Point dip)
    {
        if (_stage != Stage.Selecting || _isSelecting) return;
        _pendingElementQueryDip = dip;
        _hasPendingElementQuery = true;
        if (_elementHoverTimer == null)
        {
            RequestSmartElementDetection(dip);
            return;
        }
        _elementHoverTimer.Stop();
        _elementHoverTimer.Start();
    }

    private void StopSmartElementHoverTimer()
    {
        _hasPendingElementQuery = false;
        _elementHoverTimer?.Stop();
    }

    /// <summary>
    /// 发起一次异步 UI 元素识别（防抖后/滚轮时调用）。
    /// 绝不在 UI 线程同步查询 UIA：大表格等复杂界面 UIA 枚举可能耗时数秒，同步调用会导致程序未响应。
    /// </summary>
    private void RequestSmartElementDetection(System.Windows.Point dip)
    {
        if (_stage != Stage.Selecting || _isSelecting) return;

        var phys = DipToPhysicalPoint(dip);
        if (_elementChain.Count > 0 && phys.X == _elementQueryX && phys.Y == _elementQueryY)
        {
            ApplySmartElementVisual();
            return;
        }

        // 最近在同一窗口上识别超时过：冷却期内只用窗口级选择，避免对大表格持续反复查询
        var topHwnd = _hoverCandidates.Count > 0 ? _hoverCandidates[0].Hwnd : IntPtr.Zero;
        if (topHwnd != IntPtr.Zero && topHwnd == _smartTimeoutHwnd &&
            Environment.TickCount64 < _smartTimeoutCooldownUntil)
        {
            if (_elementChain.Count > 0 || _elementIndex >= 0)
            {
                _elementChain = new List<UiElementCandidate>();
                _elementIndex = -1;
                _elementQueryX = phys.X;
                _elementQueryY = phys.Y;
                ApplySmartElementVisual();
            }
            return;
        }

        if (_elementDetectionRunning)
        {
            // 同一时间只跑一个后台任务；期间鼠标再移动只记下最新点，任务结束后接着识别
            _pendingElementQueryDip = dip;
            _hasPendingElementQuery = true;
            return;
        }
        _ = RunSmartElementDetectionAsync(dip);
    }

    /// <summary>后台执行 UIA 识别，带超时丢弃与代次校验，结果回 UI 线程后更新高亮</summary>
    private async Task RunSmartElementDetectionAsync(System.Windows.Point dip)
    {
        if (_stage != Stage.Selecting || _isSelecting) return;

        var phys = DipToPhysicalPoint(dip);
        var boundsSnapshot = _physicalBounds;
        var candidatesSnapshot = _hoverCandidates.Count > 0
            ? new List<WindowCandidate>(_hoverCandidates)
            : null;
        var topHwnd = candidatesSnapshot is { Count: > 0 } ? candidatesSnapshot[0].Hwnd : IntPtr.Zero;

        var generation = ++_elementDetectionGeneration;
        _elementDetectionRunning = true;
        var cts = new System.Threading.CancellationTokenSource();
        _elementDetectionCts = cts;

        List<UiElementCandidate> chain;
        var timedOut = false;
        try
        {
            var task = Task.Run(
                () => UiElementDetector.DetectAt(phys.X, phys.Y, boundsSnapshot, candidatesSnapshot, cts.Token),
                cts.Token);
            var finished = await Task.WhenAny(task, Task.Delay(220));
            if (finished != task)
            {
                // 检测超过时间预算：取消并忽略结果，回退窗口级选择；后台任务会在下一个循环检查处自行退出
                timedOut = true;
                try { cts.Cancel(); } catch { /* ignore */ }
                _ = task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                chain = new List<UiElementCandidate>();
            }
            else
            {
                chain = await task;
            }
        }
        catch
        {
            chain = new List<UiElementCandidate>();
        }

        // 结果已过期（开始拖拽/切换阶段/发起了更新的识别）：直接丢弃，不碰运行标志与界面
        if (generation != _elementDetectionGeneration || _stage != Stage.Selecting || _isSelecting)
            return;

        _elementDetectionRunning = false;
        _elementQueryX = phys.X;
        _elementQueryY = phys.Y;

        if (timedOut)
        {
            // 同类复杂界面（如大表格）可能超过预算：记录冷却，短时间内不再反复深度识别
            _smartTimeoutHwnd = topHwnd;
            _smartTimeoutCooldownUntil = Environment.TickCount64 + 1200;
        }

        if (!ChainsEqual(chain, _elementChain))
        {
            _elementChain = chain;
            // 默认选中链路最深一层（最具体的元素），滚轮可向父层级回退
            _elementIndex = chain.Count >= 2 ? chain.Count - 1 : -1;
        }
        ApplySmartElementVisual();

        // 若检测过程中鼠标又移动过，接着识别最新的待处理点
        if (_hasPendingElementQuery && _stage == Stage.Selecting && !_isSelecting)
        {
            var pending = _pendingElementQueryDip;
            _hasPendingElementQuery = false;
            var pendingPhys = DipToPhysicalPoint(pending);
            if (pendingPhys.X != _elementQueryX || pendingPhys.Y != _elementQueryY)
                RequestSmartElementDetection(pending);
        }
    }

    /// <summary>取消进行中的异步识别并作废其结果（开始拖拽 / 进入调整 / 回到初选时调用）</summary>
    private void CancelSmartElementDetection()
    {
        _elementDetectionGeneration++;
        _elementDetectionRunning = false;
        _hasPendingElementQuery = false;
        try { _elementDetectionCts?.Cancel(); } catch { /* ignore */ }
    }

    private static bool ChainsEqual(List<UiElementCandidate> a, List<UiElementCandidate> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Level != b[i].Level || a[i].Bounds != b[i].Bounds) return false;
        }
        return true;
    }

    /// <summary>根据当前链路与选中层级刷新智能元素高亮、尺寸标签和底部层级面包屑</summary>
    private void ApplySmartElementVisual()
    {
        if (_stage != Stage.Selecting || _isSelecting || _elementChain.Count < 2 ||
            _elementIndex < 0 || _elementIndex >= _elementChain.Count)
        {
            HideSmartElementVisual(restoreWindowHover: true);
            return;
        }

        var el = _elementChain[_elementIndex];
        var tl = PhysicalToDip(el.Bounds.Left, el.Bounds.Top);
        var br = PhysicalToDip(el.Bounds.Right, el.Bounds.Bottom);
        var left = Math.Round(tl.X);
        var top = Math.Round(tl.Y);
        var width = Math.Max(1, Math.Round(br.X - tl.X));
        var height = Math.Max(1, Math.Round(br.Y - tl.Y));

        ElementHighlight.Margin = new Thickness(left, top, 0, 0);
        ElementHighlight.Width = width;
        ElementHighlight.Height = height;
        ElementHighlight.Visibility = Visibility.Visible;

        ElementSizeText.Text = $"{el.Bounds.Width} × {el.Bounds.Height}";
        ElementSizeTip.Margin = new Thickness(left, Math.Max(0, top - 26), 0, 0);
        ElementSizeTip.Visibility = Visibility.Visible;
        ElementSizeTip.ToolTip = string.IsNullOrWhiteSpace(el.Name) ? el.LevelName : el.DisplayName;

        // 智能元素高亮激活时隐藏旧的整窗高亮，避免两套框叠加
        WindowHighlight.Visibility = Visibility.Collapsed;
        WindowHighlightTip.Visibility = Visibility.Collapsed;

        UpdateBreadcrumb();
    }

    private void HideSmartElementVisual(bool restoreWindowHover)
    {
        ElementHighlight.Visibility = Visibility.Collapsed;
        ElementSizeTip.Visibility = Visibility.Collapsed;
        LevelBreadcrumb.Visibility = Visibility.Collapsed;
        if (restoreWindowHover && _stage == Stage.Selecting && !_isSelecting)
            ApplyHoverVisual();
    }

    private void UpdateBreadcrumb()
    {
        BreadcrumbItems.Children.Clear();
        for (var i = 0; i < _elementChain.Count; i++)
        {
            if (i > 0)
            {
                BreadcrumbItems.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = "›",
                    FontSize = 12,
                    Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x9A, 0xA0, 0xA8)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(7, 0, 7, 0)
                });
            }
            var isCurrent = i == _elementIndex;
            BreadcrumbItems.Children.Add(new System.Windows.Controls.Border
            {
                Background = isCurrent
                    ? new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF))
                    : System.Windows.Media.Brushes.Transparent,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = _elementChain[i].LevelName,
                    FontSize = 12,
                    Foreground = isCurrent
                        ? System.Windows.Media.Brushes.White
                        : new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(0x6B, 0x72, 0x7C)),
                    FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal
                }
            });
        }
        LevelBreadcrumb.Visibility = Visibility.Visible;
    }

    /// <summary>滚轮在当前元素层级链里切换父 / 子层级；返回是否已处理（已到顶/底也算已处理）</summary>
    private bool CycleSmartElementLevel(int delta)
    {
        if (_elementChain.Count < 2 || _elementIndex < 0) return false;
        var next = Math.Clamp(_elementIndex + delta, 0, _elementChain.Count - 1);
        if (next == _elementIndex) return true;
        _elementIndex = next;
        ApplySmartElementVisual();
        return true;
    }

    /// <summary>选定（Adjust 阶段）后右键：取消当前选区，回到初选态重新识别元素或自由框选</summary>
    private void ResetSelectionToSelecting()
    {
        StopSmartElementHoverTimer();
        CancelSmartElementDetection();
        _stage = Stage.Selecting;
        _dragMode = DragMode.None;
        _isSelecting = false;
        _actions.Clear();
        _redoActions.Clear();
        _preview = null;
        _selectedAction = null;
        _anchorEditMode = AnchorEditMode.None;
        _drawing = false;
        _pressedElement = null;
        _workBitmap?.Dispose();
        _workBitmap = null;

        if (IsMouseCaptured) ReleaseMouseCapture();
        if (ToolBar.IsMouseCaptured) ToolBar.ReleaseMouseCapture();
        ToolBar.Visibility = Visibility.Collapsed;
        TextOptionsBar.Visibility = Visibility.Collapsed;
        ShapePanel.Visibility = Visibility.Collapsed;
        TextInputBox.Visibility = Visibility.Collapsed;
        SetHandlesVisible(false);
        SelectionRectangle.Visibility = Visibility.Collapsed;
        SizeTip.Visibility = Visibility.Collapsed;
        EditImage.Visibility = Visibility.Collapsed;
        EditBorder.Visibility = Visibility.Collapsed;
        WindowHighlight.Visibility = Visibility.Collapsed;
        WindowHighlightTip.Visibility = Visibility.Collapsed;
        ElementHighlight.Visibility = Visibility.Collapsed;
        ElementSizeTip.Visibility = Visibility.Collapsed;
        LevelBreadcrumb.Visibility = Visibility.Collapsed;
        UpdateDimHole(0, 0, 0, 0);
        HideCrosshair();
        HideMagnifier();

        _elementChain = new List<UiElementCandidate>();
        _elementIndex = -1;
        _elementQueryX = int.MinValue;
        _elementQueryY = int.MinValue;
        _hoverWindowPhys = null;
        _hoverCandidate = null;
        _hoverCandidates.Clear();
        _hoverQueryX = int.MinValue;
        _hoverQueryY = int.MinValue;
        Cursor = Cursors.Cross;
    }

    private void ApplyHighlightBox(System.Drawing.Rectangle r, string title, string hint)
    {
        var tl = PhysicalToDip(r.Left, r.Top);
        var br = PhysicalToDip(r.Right, r.Bottom);
        var left = Math.Max(0, tl.X);
        var top = Math.Max(0, tl.Y);
        WindowHighlight.Margin = new Thickness(left, top, 0, 0);
        WindowHighlight.Width = Math.Max(0, br.X - left);
        WindowHighlight.Height = Math.Max(0, br.Y - top);
        WindowHighlight.Visibility = Visibility.Visible;

        WindowHighlightTitle.Text = TruncateTitle(title, 42);
        WindowHighlightTitle.Visibility = !string.IsNullOrWhiteSpace(title) && title != "(无标题窗口)"
            ? Visibility.Visible : Visibility.Collapsed;
        WindowHighlightHint.Text = hint;
        // 优先放在高亮框上方；空间不足则放在框内左上角
        var tipY = top >= 48 ? top - 46 : top + 4;
        var tipX = Math.Min(Math.Max(0, left), Math.Max(0, ActualWidth - 380));
        WindowHighlightTip.Margin = new Thickness(tipX, Math.Max(0, tipY), 0, 0);
        WindowHighlightTip.Visibility = Visibility.Visible;
    }

    private static string TruncateTitle(string title, int max)
        => title.Length <= max ? title : title[..max] + "…";

    private void ApplyHoverVisual()
    {
        if (_stage != Stage.Selecting || _hoverWindowPhys is not System.Drawing.Rectangle r)
        {
            WindowHighlight.Visibility = Visibility.Collapsed;
            WindowHighlightTip.Visibility = Visibility.Collapsed;
            return;
        }
        var hint = _hoverCandidates.Count > 1
            ? $"单击选元素/整窗 · 滚轮切层级 · Alt 切重叠窗口({_hoverCandidates.Count} 层) · Space 截活动窗"
            : "单击选元素/整窗 · 滚轮切层级 · Space 截活动窗";
        ApplyHighlightBox(r, _hoverCandidate?.DisplayName ?? "(无标题窗口)", hint);
    }

    /// <summary>框选时靠近窗口边缘自动贴合（至少命中两条边才生效；disableSnap 为 true 时关闭吸附）</summary>
    private (double Left, double Top, double Width, double Height, WindowCandidate? Snapped)
        ComputeSnappedSelection(System.Windows.Point start, System.Windows.Point end, bool disableSnap)
    {
        var left = Math.Min(start.X, end.X);
        var top = Math.Min(start.Y, end.Y);
        var right = Math.Max(start.X, end.X);
        var bottom = Math.Max(start.Y, end.Y);
        if (disableSnap || ActualWidth <= 0 || ActualHeight <= 0 || _snapWindows.Count == 0)
            return (left, top, right - left, bottom - top, null);

        WindowCandidate? best = null;
        int bestEdges = 0;
        double bestCost = double.MaxValue;
        double bl = left, bt = top, br = right, bb = bottom;

        foreach (var win in _snapWindows)
        {
            var tl = PhysicalToDip(win.Bounds.Left, win.Bounds.Top);
            var rb = PhysicalToDip(win.Bounds.Right, win.Bounds.Bottom);
            int edges = 0;
            double cost = 0;
            double nLeft = left, nTop = top, nRight = right, nBottom = bottom;

            if (Math.Abs(left - tl.X) <= SnapThresholdDip) { nLeft = tl.X; edges++; cost += Math.Abs(left - tl.X); }
            if (Math.Abs(top - tl.Y) <= SnapThresholdDip) { nTop = tl.Y; edges++; cost += Math.Abs(top - tl.Y); }
            if (Math.Abs(right - rb.X) <= SnapThresholdDip) { nRight = rb.X; edges++; cost += Math.Abs(right - rb.X); }
            if (Math.Abs(bottom - rb.Y) <= SnapThresholdDip) { nBottom = rb.Y; edges++; cost += Math.Abs(bottom - rb.Y); }

            if (edges > bestEdges || (edges == bestEdges && edges > 0 && cost < bestCost))
            {
                bestEdges = edges;
                bestCost = cost;
                best = win;
                bl = nLeft; bt = nTop; br = nRight; bb = nBottom;
            }
        }
        if (bestEdges < 2) return (left, top, right - left, bottom - top, null);
        return (bl, bt, Math.Max(1, br - bl), Math.Max(1, bb - bt), best);
    }

    /// <summary>
    /// 自由框选时应用修饰键约束：
    /// Shift = 锁定正方形（以起点为锚点）；Alt = 以起点为中心向四周对称扩散；二者同时 = 居中正方形。
    /// 结果钳制在屏幕范围内并取整，返回 DIP 矩形。
    /// </summary>
    private (double Left, double Top, double Width, double Height) ComputeFreeSelection(
        System.Windows.Point start, System.Windows.Point cur, bool square, bool center)
    {
        var aw = Math.Max(1, ActualWidth);
        var ah = Math.Max(1, ActualHeight);
        var dx = cur.X - start.X;
        var dy = cur.Y - start.Y;
        if (square)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = (dx >= 0 ? 1 : -1) * side;
            dy = (dy >= 0 ? 1 : -1) * side;
        }

        double l, t, r, b;
        if (center)
        {
            var halfW = Math.Abs(dx);
            var halfH = Math.Abs(dy);
            if (square)
            {
                var half = Math.Max(halfW, halfH);
                halfW = halfH = half;
            }
            halfW = Math.Min(halfW, Math.Min(start.X, aw - start.X));
            halfH = Math.Min(halfH, Math.Min(start.Y, ah - start.Y));
            if (square)
            {
                var half = Math.Min(halfW, halfH);
                halfW = halfH = half;
            }
            l = start.X - halfW;
            r = start.X + halfW;
            t = start.Y - halfH;
            b = start.Y + halfH;
        }
        else
        {
            l = Math.Min(start.X, start.X + dx);
            r = Math.Max(start.X, start.X + dx);
            t = Math.Min(start.Y, start.Y + dy);
            b = Math.Max(start.Y, start.Y + dy);
            l = Math.Clamp(l, 0, aw);
            r = Math.Clamp(r, 0, aw);
            t = Math.Clamp(t, 0, ah);
            b = Math.Clamp(b, 0, ah);
        }

        var left = Math.Round(l);
        var top = Math.Round(t);
        return (left, top, Math.Max(1, Math.Round(r) - left), Math.Max(1, Math.Round(b) - top));
    }

    private void ApplySnapHighlight(WindowCandidate? snapped, bool disableSnap)
    {
        if (snapped == null || disableSnap)
        {
            WindowHighlight.Visibility = Visibility.Collapsed;
            WindowHighlightTip.Visibility = Visibility.Collapsed;
            return;
        }
        ApplyHighlightBox(snapped.Bounds, "已贴合：" + snapped.DisplayName,
            "松开左键完成选取 · Shift 锁定正方形 · Alt 居中对称");
    }

    /// <summary>一键截取触发截图前的前台窗口</summary>
    private void SelectForegroundWindow()
    {
        if (WindowDetector.TryGetWindowByHandle(InitialForegroundWindow, out var r, out _))
        {
            EnterAdjustFromPhysical(r);
            return;
        }
        if (_hoverWindowPhys is System.Drawing.Rectangle hw)
        {
            EnterAdjustFromPhysical(hw);
            return;
        }
        SelectFullScreen();
    }

    // ==================== 阶段三：标注 ====================

    /// <summary>从选区调整进入标注：裁剪选区底图、显示编辑层与工具栏，并激活指定工具</summary>
    private void EnterEditing(AnnotationTool tool)
    {
        var phys = GetSelectionPhysicalRect();
        if (phys.Width < 2 || phys.Height < 2) return;

        _actions.Clear();
        _redoActions.Clear();
        _preview = null;
        _selectedAction = null;
        _anchorEditMode = AnchorEditMode.None;
        _numberSeed = 0;
        _workBitmap?.Dispose();
        var crop = new System.Drawing.Rectangle(phys.X - _physicalBounds.X, phys.Y - _physicalBounds.Y, phys.Width, phys.Height);
        _workBitmap = _fullScreenBitmap!.Clone(crop, _fullScreenBitmap.PixelFormat);

        UpdateEditVisual();

        SelectionRectangle.Visibility = Visibility.Collapsed;
        SizeTip.Visibility = Visibility.Collapsed;
        SetHandlesVisible(false);
        HideCrosshair();
        HideMagnifier();
        WindowHighlight.Visibility = Visibility.Collapsed;

        EditImage.Visibility = Visibility.Visible;
        EditBorder.Visibility = Visibility.Visible;

        _currentTool = tool;
        HighlightToolButton(tool.ToString());
        RenderCurrent();

        _stage = Stage.Editing;
        // 编辑阶段仍显示选区 8 个控制点：画了箭头等内容后也能继续调整裁剪边框
        SetHandlesVisible(true);
        UpdateHandles();
        ToolBar.Visibility = Visibility.Visible;
        PositionToolbar();
        Cursor = CursorForTool(tool);
        if (tool == AnnotationTool.Text) ShowTextOptionsBar();
        else HideTextOptionsBar();
        if (AnnotationRenderer.IsShapeTool(tool)) ShowShapePanel();
        else HideShapePanel();
    }

    /// <summary>同步编辑预览图与边框的显示区域</summary>
    private void UpdateEditVisual()
    {
        EditImage.Margin = new Thickness(_selTopLeftDip.X, _selTopLeftDip.Y, 0, 0);
        EditImage.Width = _selWidthDip;
        EditImage.Height = _selHeightDip;
        EditBorder.Margin = new Thickness(_selTopLeftDip.X, _selTopLeftDip.Y, 0, 0);
        EditBorder.Width = _selWidthDip;
        EditBorder.Height = _selHeightDip;
    }

    /// <summary>
    /// Editing 阶段拖 8 个控制点：从原整屏图重新裁剪，并把已画标注按整屏坐标平移到新裁剪图，
    /// 这样画了箭头等内容后仍可自由调整选区边框，且标注不会错位。
    /// </summary>
    private void ApplyEditSelectionResize(System.Windows.Point p)
    {
        ComputeAdjustedSelection(p, out var left, out var top, out var width, out var height);
        var oldPhys = DipRectToPhysical(_selTopLeftDip.X, _selTopLeftDip.Y, _selWidthDip, _selHeightDip);
        var newPhys = DipRectToPhysical(left, top, width, height);
        if (newPhys.Width < 2 || newPhys.Height < 2 || newPhys == oldPhys) return;

        var crop = new System.Drawing.Rectangle(newPhys.X - _physicalBounds.X, newPhys.Y - _physicalBounds.Y,
            newPhys.Width, newPhys.Height);
        crop.Intersect(new System.Drawing.Rectangle(0, 0, _fullScreenBitmap!.Width, _fullScreenBitmap.Height));
        if (crop.Width < 1 || crop.Height < 1) return;

        var newWork = _fullScreenBitmap.Clone(crop, _fullScreenBitmap.PixelFormat);
        var shiftX = oldPhys.X - newPhys.X;
        var shiftY = oldPhys.Y - newPhys.Y;
        foreach (var a in _actions)
        {
            a.X1 += shiftX;
            a.Y1 += shiftY;
            a.X2 += shiftX;
            a.Y2 += shiftY;
            if (a.Points.Count > 0)
                for (var i = 0; i < a.Points.Count; i++)
                    a.Points[i] = new System.Drawing.Point(a.Points[i].X + shiftX, a.Points[i].Y + shiftY);
        }
        _redoActions.Clear();

        _workBitmap?.Dispose();
        _workBitmap = newWork;
        _selTopLeftDip = new System.Windows.Point(left, top);
        _selWidthDip = width;
        _selHeightDip = height;
        UpdateEditVisual();
        UpdateHandles();
        RenderCurrent();
    }

    private void EnsureWorkBitmap()
    {
        if (_workBitmap != null || _fullScreenBitmap == null) return;
        var phys = GetSelectionPhysicalRect();
        if (phys.Width < 1 || phys.Height < 1)
            phys = new System.Drawing.Rectangle(_physicalBounds.X, _physicalBounds.Y, _physicalBounds.Width, _physicalBounds.Height);
        var crop = new System.Drawing.Rectangle(phys.X - _physicalBounds.X, phys.Y - _physicalBounds.Y, phys.Width, phys.Height);
        crop.Intersect(new System.Drawing.Rectangle(0, 0, _fullScreenBitmap.Width, _fullScreenBitmap.Height));
        if (crop.Width < 1 || crop.Height < 1) return;
        _workBitmap = _fullScreenBitmap.Clone(crop, _fullScreenBitmap.PixelFormat);
    }

    /// <summary>DIP 坐标 → 选区底图物理像素坐标（比例映射，裁剪到边界内）</summary>
    private System.Drawing.Point ToPhysicalPixel(System.Windows.Point dip)
    {
        var rx = _selWidthDip > 0 ? (dip.X - _selTopLeftDip.X) / _selWidthDip : 0;
        var ry = _selHeightDip > 0 ? (dip.Y - _selTopLeftDip.Y) / _selHeightDip : 0;
        var w = _workBitmap!.Width;
        var h = _workBitmap.Height;
        return new System.Drawing.Point(
            Math.Max(0, Math.Min(w - 1, (int)(rx * w))),
            Math.Max(0, Math.Min(h - 1, (int)(ry * h))));
    }

    private void RenderCurrent()
    {
        if (_workBitmap == null) return;
        // 锚点只画在编辑预览层；BuildResult() 调用 Render 时不传 selected，最终图片不含锚点
        using var composed = AnnotationRenderer.Render(_workBitmap, _actions, _preview, _selectedAction);
        EditImage.Source = ScreenCaptureService.ToBitmapSource(composed);
    }

    /// <summary>选区底图物理像素 → 窗口 DIP 坐标</summary>
    private System.Windows.Point ToDipFromPhysical(System.Drawing.Point phys)
    {
        var w = _workBitmap!.Width;
        var h = _workBitmap.Height;
        return new System.Windows.Point(
            _selTopLeftDip.X + (double)phys.X / w * _selWidthDip,
            _selTopLeftDip.Y + (double)phys.Y / h * _selHeightDip);
    }

    /// <summary>命中测试标注的锚点与主体（DIP 容差，与 DPI 无关）</summary>
    private static AnchorEditMode HitTestAnchor(AnnotationAction a, System.Windows.Point dip,
        System.Windows.Point startDip, System.Windows.Point endDip, System.Drawing.Point physDip)
    {
        const double handleRadius = 10;
        const double lineRadius = 7;
        if (a.Tool == AnnotationTool.Text)
        {
            var l = Math.Min(startDip.X, endDip.X);
            var t = Math.Min(startDip.Y, endDip.Y);
            var r = Math.Max(startDip.X, endDip.X);
            var b = Math.Max(startDip.Y, endDip.Y);
            if (dip.X >= l - 6 && dip.X <= r + 6 && dip.Y >= t - 4 && dip.Y <= b + 4)
                return AnchorEditMode.Move;
            return AnchorEditMode.None;
        }
        if (a.Tool is AnnotationTool.Arrow or AnnotationTool.Line)
        {
            if (Distance(dip, startDip) <= handleRadius) return AnchorEditMode.Start;
            if (Distance(dip, endDip) <= handleRadius) return AnchorEditMode.End;
            if (DistanceToSegment(dip, startDip, endDip) <= lineRadius) return AnchorEditMode.Move;
            return AnchorEditMode.None;
        }
        if (a.Tool is AnnotationTool.Rect or AnnotationTool.RoundRect or AnnotationTool.Ellipse
            or AnnotationTool.Mosaic or AnnotationTool.Blur
            or AnnotationTool.CalloutRect or AnnotationTool.CalloutEllipse)
        {
            var l = Math.Min(startDip.X, endDip.X);
            var t = Math.Min(startDip.Y, endDip.Y);
            var r = Math.Max(startDip.X, endDip.X);
            var b = Math.Max(startDip.Y, endDip.Y);
            var mx = (l + r) / 2.0;
            var my = (t + b) / 2.0;
            var handles = new[]
            {
                new System.Windows.Point(l, t), new System.Windows.Point(mx, t), new System.Windows.Point(r, t),
                new System.Windows.Point(r, my), new System.Windows.Point(r, b), new System.Windows.Point(mx, b),
                new System.Windows.Point(l, b), new System.Windows.Point(l, my)
            };
            for (var i = 0; i < handles.Length; i++)
                if (Distance(dip, handles[i]) <= handleRadius) return AnchorEditMode.HandleNW + i;
            if (dip.X >= l - 2 && dip.X <= r + 2 && dip.Y >= t - 2 && dip.Y <= b + 2)
                return AnchorEditMode.Move;
            return AnchorEditMode.None;
        }
        if (IsPolygonShape(a.Tool))
        {
            // 多边形图形：包围盒控制点 + 图形内部命中（点在图形外不算命中，避免误拖动）
            var l = Math.Min(startDip.X, endDip.X);
            var t = Math.Min(startDip.Y, endDip.Y);
            var r = Math.Max(startDip.X, endDip.X);
            var b = Math.Max(startDip.Y, endDip.Y);
            var mx = (l + r) / 2.0;
            var my = (t + b) / 2.0;
            var handles = new[]
            {
                new System.Windows.Point(l, t), new System.Windows.Point(mx, t), new System.Windows.Point(r, t),
                new System.Windows.Point(r, my), new System.Windows.Point(r, b), new System.Windows.Point(mx, b),
                new System.Windows.Point(l, b), new System.Windows.Point(l, my)
            };
            for (var i = 0; i < handles.Length; i++)
                if (Distance(dip, handles[i]) <= handleRadius) return AnchorEditMode.HandleNW + i;
            var physRect = new System.Drawing.Rectangle(
                Math.Min(a.X1, a.X2), Math.Min(a.Y1, a.Y2),
                Math.Abs(a.X2 - a.X1), Math.Abs(a.Y2 - a.Y1));
            var pts = AnnotationRenderer.GetPolygonPoints(a.Tool, physRect);
            if (AnnotationRenderer.PointInPolygon(pts, new PointF(physDip.X, physDip.Y)))
                return AnchorEditMode.Move;
            return AnchorEditMode.None;
        }
        return AnchorEditMode.None;
    }

    /// <summary>多边形类图形（三角形/菱形/多边形/星形/箭头块）</summary>
    private static bool IsPolygonShape(AnnotationTool tool) => tool is
        AnnotationTool.Triangle or AnnotationTool.Diamond or AnnotationTool.Pentagon or
        AnnotationTool.Hexagon or AnnotationTool.Star or AnnotationTool.BlockArrow;

    private static double Distance(System.Windows.Point a, System.Windows.Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double DistanceToSegment(System.Windows.Point p, System.Windows.Point a, System.Windows.Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-6) return Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        return Distance(p, new System.Windows.Point(a.X + t * dx, a.Y + t * dy));
    }

    /// <summary>从后往前找命中的标注（后画的优先）</summary>
    private (AnnotationAction Action, AnchorEditMode Mode) FindAnchorHit(System.Windows.Point dip)
    {
        var physDip = ToPhysicalPixel(dip);
        for (var i = _actions.Count - 1; i >= 0; i--)
        {
            var a = _actions[i];
            if (a.Tool == AnnotationTool.Text && (a.X2 <= a.X1 || a.Y2 <= a.Y1))
                AnnotationRenderer.UpdateTextBounds(a); // 兼容旧标注未记录包围盒的情况

            // 序号：命中圆形标记范围即可选中并整体拖动（半径按绘制公式 10+粗细，换算为 DIP）
            if (a.Tool == AnnotationTool.Number)
            {
                var center = ToDipFromPhysical(new System.Drawing.Point(a.X1, a.Y1));
                var dipScale = _workBitmap != null && _workBitmap.Width > 0
                    ? (double)_selWidthDip / _workBitmap.Width : 1.0;
                var radiusDip = Math.Max(8, (10 + a.Thickness) * dipScale) + 4;
                if (Distance(dip, center) <= radiusDip)
                    return (a, AnchorEditMode.Move);
                continue;
            }

            // 气泡尾巴尖端的圆点优先命中，方便把尾巴拖到目标位置
            if (AnnotationRenderer.IsCalloutTool(a.Tool) && a.TailX >= 0 && a.TailY >= 0)
            {
                var tailDip = ToDipFromPhysical(new System.Drawing.Point(a.TailX, a.TailY));
                if (Distance(dip, tailDip) <= 12) return (a, AnchorEditMode.Tail);
            }

            var mode = HitTestAnchor(a, dip, ToDipFromPhysical(new System.Drawing.Point(a.X1, a.Y1)),
                ToDipFromPhysical(new System.Drawing.Point(a.X2, a.Y2)), physDip);
            if (mode != AnchorEditMode.None) return (a, mode);
        }
        return (null!, AnchorEditMode.None);
    }

    private void BeginAnchorEdit(AnnotationAction action, AnchorEditMode mode, System.Drawing.Point phys)
    {
        _selectedAction = action;
        _anchorEditMode = mode;
        _anchorDragStartPhys = phys;
        _anchorOrigX1 = action.X1;
        _anchorOrigY1 = action.Y1;
        _anchorOrigX2 = action.X2;
        _anchorOrigY2 = action.Y2;
        _anchorOrigTailX = action.TailX;
        _anchorOrigTailY = action.TailY;
        _drawing = false;
        _preview = null;
        CaptureMouse();
        RenderCurrent();
    }

    private void HandleEditMouseDown(MouseButtonEventArgs e)
    {
        if (IsAncestor(ToolBar, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(TextOptionsBar, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(ShapePanel, e.OriginalSource as DependencyObject)) return;
        if (IsAncestor(TextInputBox, e.OriginalSource as DependencyObject)) return;

        var dip = e.GetPosition(this);

        // 图形面板打开时，在屏幕上落笔即收起面板（本次点击仍按当前工具绘制）
        if (ShapePanel.Visibility == Visibility.Visible) HideShapePanel();

        // 优先命中选区 8 个控制点：仅在选择工具下允许调整裁剪边框。
        // 其它工具下靠近边缘点击应正常落笔（画笔等），不抢占绘制。
        if (_currentTool == AnnotationTool.Select)
        {
            var resizeMode = HitTestHandle(dip);
            if (resizeMode != DragMode.None)
            {
                _editSelectionResizing = true;
                _selectedAction = null;
                _anchorEditMode = AnchorEditMode.None;
                BeginAdjustDrag(resizeMode, dip);
                RenderCurrent();
                return;
            }
        }

        if (dip.X < _selTopLeftDip.X || dip.Y < _selTopLeftDip.Y ||
            dip.X > _selTopLeftDip.X + _selWidthDip || dip.Y > _selTopLeftDip.Y + _selHeightDip)
            return;

        // 标注/调整完成后双击截图区域：撤销双击第一下的误画/误动，再带原有标注复制到剪贴板
        if (ShouldDoubleClickCopy(e.ClickCount, dip))
        {
            e.Handled = true;
            RollbackFirstClickForDoubleCopy();
            CopyToClipboardAndFinish();
            return;
        }

        if (e.ClickCount == 1)
            SnapshotBeforeClick();

        var phys = ToPhysicalPixel(dip);

        // 文字工具下输入框已经显示：再点一下屏幕即提交并退出输入框（再点其它地方可重新输入）
        if (_currentTool == AnnotationTool.Text && TextInputBox.Visibility == Visibility.Visible)
        {
            CommitTextInput();
            return;
        }

        // 选择工具，或当前工具为可编辑的标注时：优先命中已有标注的锚点/主体，进入编辑
        if (_currentTool is AnnotationTool.Select or AnnotationTool.Arrow or AnnotationTool.Line
            or AnnotationTool.Mosaic or AnnotationTool.Blur
            or AnnotationTool.Text
            || AnnotationRenderer.IsShapeTool(_currentTool))
        {
            var (hit, mode) = FindAnchorHit(dip);
            if (hit != null && mode != AnchorEditMode.None)
            {
                BeginAnchorEdit(hit, mode, phys);
                return;
            }
            if (_currentTool == AnnotationTool.Select)
            {
                if (_selectedAction != null) { _selectedAction = null; RenderCurrent(); }
                return;
            }
            // 未命中已有标注：清掉旧选中，准备画新的
            if (_selectedAction != null) { _selectedAction = null; RenderCurrent(); }
        }
        else if (_selectedAction != null)
        {
            _selectedAction = null;
            RenderCurrent();
        }

        if (_currentTool == AnnotationTool.Number)
        {
            AddAction(new AnnotationAction
            {
                Tool = AnnotationTool.Number, X1 = phys.X, Y1 = phys.Y,
                Number = ++_numberSeed, Color = _currentColor, Thickness = _thickness
            });
            RenderCurrent();
            return;
        }

        if (_currentTool == AnnotationTool.Text)
        {
            ShowTextInput(dip);
            return;
        }

        _drawing = true;
        _preview = new AnnotationAction
        {
            Tool = _currentTool, Color = _currentColor, Thickness = _thickness,
            X1 = phys.X, Y1 = phys.Y, X2 = phys.X, Y2 = phys.Y
        };
        if (_currentTool is AnnotationTool.Freehand or AnnotationTool.Highlight)
            _preview.Points.Add(phys);
        CaptureMouse();
    }

    private void SnapshotBeforeClick()
    {
        _pressActionCount = _actions.Count;
        _pressPositions = new List<(AnnotationAction, int, int, int, int)>(_actions.Count);
        foreach (var a in _actions)
            _pressPositions.Add((a, a.X1, a.Y1, a.X2, a.Y2));
    }

    private void RollbackFirstClickForDoubleCopy()
    {
        while (_actions.Count > _pressActionCount)
            _actions.RemoveAt(_actions.Count - 1);

        if (_pressPositions != null)
        {
            foreach (var (action, x1, y1, x2, y2) in _pressPositions)
            {
                action.X1 = x1;
                action.Y1 = y1;
                action.X2 = x2;
                action.Y2 = y2;
            }
        }

        _preview = null;
        _drawing = false;
        _anchorEditMode = AnchorEditMode.None;
        _selectedAction = null;
    }

    /// <summary>是否满足「标注阶段双击选区内复制」：单击、选区外、正在画标注或正在输入文字时不触发</summary>
    private bool ShouldDoubleClickCopy(int clickCount, System.Windows.Point dip)
    {
        if (_stage != Stage.Editing || clickCount < 2) return false;
        if (_drawing || _anchorEditMode != AnchorEditMode.None) return false;
        if (TextInputBox.Visibility == Visibility.Visible) return false;
        return dip.X >= _selTopLeftDip.X && dip.Y >= _selTopLeftDip.Y &&
               dip.X <= _selTopLeftDip.X + _selWidthDip && dip.Y <= _selTopLeftDip.Y + _selHeightDip;
    }

    private void HandleEditMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        var dip = e.GetPosition(this);

        if (_editSelectionResizing)
        {
            ApplyEditSelectionResize(dip);
            return;
        }

        // 悬停选区控制点时给出缩放光标：仅在选择工具下生效。
        // 画笔/文字/图形等工具下必须保持工具自己的光标（铅笔等），
        // 否则鼠标靠近截图边缘时会被误改成 ↕ / ↔ 调整箭头，点击还会误触裁剪缩放。
        if (_currentTool == AnnotationTool.Select)
        {
            var selResize = HitTestHandle(dip);
            if (selResize != DragMode.None)
            {
                Cursor = CursorForMode(selResize);
                return;
            }
        }

        var phys = ToPhysicalPixel(dip);

        // 拖动锚点或整体移动已选中的标注（含文字）：必须优先于文字工具的光标分支，
        // 否则文字工具下拖动已上屏文字会被提前 return，导致文字无法移动
        if (_anchorEditMode != AnchorEditMode.None && _selectedAction != null)
        {
            var w = _workBitmap!.Width;
            var h = _workBitmap.Height;
            var dx = phys.X - _anchorDragStartPhys.X;
            var dy = phys.Y - _anchorDragStartPhys.Y;
            switch (_anchorEditMode)
            {
                case AnchorEditMode.Start:
                    _selectedAction.X1 = Math.Clamp(_anchorOrigX1 + dx, 0, w - 1);
                    _selectedAction.Y1 = Math.Clamp(_anchorOrigY1 + dy, 0, h - 1);
                    break;
                case AnchorEditMode.End:
                    _selectedAction.X2 = Math.Clamp(_anchorOrigX2 + dx, 0, w - 1);
                    _selectedAction.Y2 = Math.Clamp(_anchorOrigY2 + dy, 0, h - 1);
                    break;
                case AnchorEditMode.Move:
                    if (_selectedAction.Tool == AnnotationTool.Number)
                    {
                        // 序号只有中心点 (X1,Y1)，X2/Y2 无意义：按中心点平移并钳制在画布内
                        _selectedAction.X1 = Math.Clamp(_anchorOrigX1 + dx, 0, w - 1);
                        _selectedAction.Y1 = Math.Clamp(_anchorOrigY1 + dy, 0, h - 1);
                        break;
                    }
                    var minX = Math.Min(_anchorOrigX1, _anchorOrigX2);
                    var maxX = Math.Max(_anchorOrigX1, _anchorOrigX2);
                    var minY = Math.Min(_anchorOrigY1, _anchorOrigY2);
                    var maxY = Math.Max(_anchorOrigY1, _anchorOrigY2);
                    dx = Math.Clamp(dx, -minX, w - 1 - maxX);
                    dy = Math.Clamp(dy, -minY, h - 1 - maxY);
                    _selectedAction.X1 = _anchorOrigX1 + dx;
                    _selectedAction.Y1 = _anchorOrigY1 + dy;
                    _selectedAction.X2 = _anchorOrigX2 + dx;
                    _selectedAction.Y2 = _anchorOrigY2 + dy;
                    // 气泡尾巴跟着图形一起移动
                    if (_anchorOrigTailX >= 0 && _anchorOrigTailY >= 0)
                    {
                        _selectedAction.TailX = Math.Clamp(_anchorOrigTailX + dx, 0, w - 1);
                        _selectedAction.TailY = Math.Clamp(_anchorOrigTailY + dy, 0, h - 1);
                    }
                    break;
                case AnchorEditMode.Tail:
                    _selectedAction.TailX = Math.Clamp(_anchorOrigTailX + dx, 0, w - 1);
                    _selectedAction.TailY = Math.Clamp(_anchorOrigTailY + dy, 0, h - 1);
                    break;
                case >= AnchorEditMode.HandleNW and <= AnchorEditMode.HandleW:
                {
                    const int minSize = 4;
                    var origLeft = Math.Min(_anchorOrigX1, _anchorOrigX2);
                    var origTop = Math.Min(_anchorOrigY1, _anchorOrigY2);
                    var origRight = Math.Max(_anchorOrigX1, _anchorOrigX2);
                    var origBottom = Math.Max(_anchorOrigY1, _anchorOrigY2);
                    var left = origLeft;
                    var top = origTop;
                    var right = origRight;
                    var bottom = origBottom;
                    var maxLeft = Math.Max(0, origRight - minSize);
                    var minRight = Math.Min(w - 1, origLeft + minSize);
                    var maxTop = Math.Max(0, origBottom - minSize);
                    var minBottom = Math.Min(h - 1, origTop + minSize);
                    switch (_anchorEditMode)
                    {
                        case AnchorEditMode.HandleNW:
                            left = Math.Clamp(origLeft + dx, 0, maxLeft);
                            top = Math.Clamp(origTop + dy, 0, maxTop);
                            break;
                        case AnchorEditMode.HandleN:
                            top = Math.Clamp(origTop + dy, 0, maxTop);
                            break;
                        case AnchorEditMode.HandleNE:
                            right = Math.Clamp(origRight + dx, minRight, w - 1);
                            top = Math.Clamp(origTop + dy, 0, maxTop);
                            break;
                        case AnchorEditMode.HandleE:
                            right = Math.Clamp(origRight + dx, minRight, w - 1);
                            break;
                        case AnchorEditMode.HandleSE:
                            right = Math.Clamp(origRight + dx, minRight, w - 1);
                            bottom = Math.Clamp(origBottom + dy, minBottom, h - 1);
                            break;
                        case AnchorEditMode.HandleS:
                            bottom = Math.Clamp(origBottom + dy, minBottom, h - 1);
                            break;
                        case AnchorEditMode.HandleSW:
                            left = Math.Clamp(origLeft + dx, 0, maxLeft);
                            bottom = Math.Clamp(origBottom + dy, minBottom, h - 1);
                            break;
                        case AnchorEditMode.HandleW:
                            left = Math.Clamp(origLeft + dx, 0, maxLeft);
                            break;
                    }
                    _selectedAction.X1 = left;
                    _selectedAction.Y1 = top;
                    _selectedAction.X2 = right;
                    _selectedAction.Y2 = bottom;
                    break;
                }
            }
            RenderCurrent();
            return;
        }

        // 文字工具：输入文字时鼠标为 IBeam，悬停已完成文字时为 SizeAll（可拖动）
        if (_currentTool == AnnotationTool.Text)
        {
            if (TextInputBox.Visibility == Visibility.Visible)
            {
                Cursor = Cursors.IBeam;
                return;
            }
            var (_, textHit) = FindAnchorHit(dip);
            Cursor = textHit == AnchorEditMode.Move ? Cursors.SizeAll : Cursors.IBeam;
            return;
        }

        // 可编辑工具下给出光标反馈（悬停锚点或主体时提示可拖动）
        if (!_drawing && (_currentTool is AnnotationTool.Select or AnnotationTool.Arrow or AnnotationTool.Line
            or AnnotationTool.Mosaic or AnnotationTool.Blur
            or AnnotationTool.Text
            || AnnotationRenderer.IsShapeTool(_currentTool)))
        {
            var (_, hit) = FindAnchorHit(dip);
            Cursor = CursorForAnchor(hit, _currentTool);
            return;
        }

        // 画笔 / 高亮 / 序号：悬停或绘制时始终显示工具自身光标（铅笔 / 十字），
        // 不能被已选标注的控制点或选区手柄覆盖成缩放箭头
        if (_currentTool is AnnotationTool.Freehand or AnnotationTool.Highlight or AnnotationTool.Number)
            Cursor = CursorForTool(_currentTool);

        if (!_drawing || _preview == null) return;
        if (_preview.Tool is AnnotationTool.Freehand or AnnotationTool.Highlight)
        {
            var last = _preview.Points.Count > 0 ? _preview.Points[^1] : new System.Drawing.Point(-1, -1);
            if (phys.X != last.X || phys.Y != last.Y)
                _preview.Points.Add(phys);
        }
        else
        {
            _preview.X2 = phys.X;
            _preview.Y2 = phys.Y;
        }
        RenderCurrent();
    }

    private static System.Windows.Input.Cursor? _pencilCursor;

    /// <summary>自由画笔的铅笔光标：32×32 透明底，热点在左下笔尖</summary>
    private static System.Windows.Input.Cursor PencilCursor => _pencilCursor ??= BuildPencilCursor();

    /// <summary>按工具返回默认光标（文字 IBeam、画笔铅笔、选择箭头，其它十字）</summary>
    private static System.Windows.Input.Cursor CursorForTool(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Text => Cursors.IBeam,
        AnnotationTool.Freehand => PencilCursor,
        AnnotationTool.Select => Cursors.Arrow,
        _ => Cursors.Cross
    };

    /// <summary>用 GDI+ 画出斜向铅笔，再按 .cur 格式（32bpp DIB + AND 掩码）构造成 WPF 光标</summary>
    private static System.Windows.Input.Cursor BuildPencilCursor()
    {
        const int size = 32;
        const int hotX = 3, hotY = 29;
        using var bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.Clear(System.Drawing.Color.Transparent);

            // 笔尖 (3,29) → 笔尾 (24,8) 的 45° 斜向铅笔
            var tip = new System.Drawing.PointF(3f, 29f);
            const float ax = 0.7071f, ay = -0.7071f;
            const float nx = 0.7071f, ny = 0.7071f;
            const float halfW = 5.2f;
            System.Drawing.PointF P(float along, float side) => new(
                tip.X + ax * along + nx * side,
                tip.Y + ay * along + ny * side);

            using var outline = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 46, 46, 52), 1.4f)
            {
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            };

            // 木质笔尖
            var wood = new[] { P(0, 0), P(6.5f, halfW), P(6.5f, -halfW) };
            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 245, 214, 167)))
                g.FillPolygon(b, wood);
            g.DrawPolygon(outline, wood);
            // 铅笔芯
            var lead = new[] { P(0, 0), P(2.6f, 1.7f), P(2.6f, -1.7f) };
            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 62, 62, 70)))
                g.FillPolygon(b, lead);
            // 黄色笔杆
            var body = new[] { P(6.5f, halfW), P(21.5f, halfW), P(21.5f, -halfW), P(6.5f, -halfW) };
            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 255, 200, 61)))
                g.FillPolygon(b, body);
            g.DrawPolygon(outline, body);
            // 笔杆高光
            using (var hp = new System.Drawing.Pen(System.Drawing.Color.FromArgb(190, 255, 244, 190), 1.5f))
                g.DrawLine(hp, P(8f, -halfW * 0.45f), P(20f, -halfW * 0.45f));
            // 金属箍
            var ferrule = new[] { P(21.5f, halfW), P(24.5f, halfW), P(24.5f, -halfW), P(21.5f, -halfW) };
            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 176, 186, 198)))
                g.FillPolygon(b, ferrule);
            g.DrawPolygon(outline, ferrule);
            // 橡皮
            var eraser = new[] { P(24.5f, halfW), P(27.5f, halfW), P(27.5f, -halfW), P(24.5f, -halfW) };
            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 240, 128, 128)))
                g.FillPolygon(b, eraser);
            g.DrawPolygon(outline, eraser);
        }

        // 预取像素，避免重复 GetPixel
        var pixels = new System.Drawing.Color[size, size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                pixels[x, y] = bmp.GetPixel(x, y);

        var stride = ((size + 31) / 32) * 4; // AND 掩码每行 4 字节对齐
        var xorSize = size * size * 4;
        var andSize = stride * size;
        var dibSize = 40 + xorSize + andSize;
        var buf = new byte[6 + 16 + dibSize];
        using var ms = new System.IO.MemoryStream(buf);
        using var bw = new System.IO.BinaryWriter(ms);
        // ICONDIR
        bw.Write((ushort)0);
        bw.Write((ushort)2); // 2 = 光标
        bw.Write((ushort)1);
        // ICONDIRENTRY
        bw.Write((byte)size);
        bw.Write((byte)size);
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((ushort)hotX);
        bw.Write((ushort)hotY);
        bw.Write(dibSize);
        bw.Write(22);
        // BITMAPINFOHEADER（光标 DIB 高度为 2 倍）
        bw.Write(40);
        bw.Write(size);
        bw.Write(size * 2);
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write(0);
        bw.Write(xorSize);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        // XOR 位图：自下而上 BGRA
        for (var y = size - 1; y >= 0; y--)
            for (var x = 0; x < size; x++)
            {
                var c = pixels[x, y];
                bw.Write(c.B);
                bw.Write(c.G);
                bw.Write(c.R);
                bw.Write(c.A);
            }
        // AND 掩码：自下而上，全透明像素置 1（保留背景）
        for (var y = size - 1; y >= 0; y--)
        {
            var row = new byte[stride];
            for (var x = 0; x < size; x++)
                if (pixels[x, y].A == 0)
                    row[x / 8] |= (byte)(0x80 >> (x % 8));
            bw.Write(row);
        }
        bw.Flush();
        using var cursorStream = new System.IO.MemoryStream(buf);
        return new System.Windows.Input.Cursor(cursorStream);
    }

    private static System.Windows.Input.Cursor CursorForAnchor(AnchorEditMode mode, AnnotationTool tool)
    {
        if (mode == AnchorEditMode.Move) return Cursors.SizeAll;
        if (mode == AnchorEditMode.Tail) return Cursors.SizeAll;
        if (mode == AnchorEditMode.None) return tool == AnnotationTool.Select ? Cursors.Arrow : CursorForTool(tool);
        if (mode is AnchorEditMode.Start or AnchorEditMode.End) return Cursors.Cross;
        return mode switch
        {
            AnchorEditMode.HandleNW or AnchorEditMode.HandleSE => Cursors.SizeNWSE,
            AnchorEditMode.HandleNE or AnchorEditMode.HandleSW => Cursors.SizeNESW,
            AnchorEditMode.HandleN or AnchorEditMode.HandleS => Cursors.SizeNS,
            AnchorEditMode.HandleE or AnchorEditMode.HandleW => Cursors.SizeWE,
            _ => Cursors.Arrow
        };
    }

    private void HandleEditMouseUp(MouseButtonEventArgs e)
    {
        if (_editSelectionResizing)
        {
            _editSelectionResizing = false;
            _dragMode = DragMode.None;
            Cursor = CursorForTool(_currentTool);
            PositionToolbar();
            ReleaseMouseCapture();
            return;
        }
        if (_anchorEditMode != AnchorEditMode.None)
        {
            _anchorEditMode = AnchorEditMode.None;
            ReleaseMouseCapture();
            RenderCurrent();
            return;
        }
        if (!_drawing) return;
        _drawing = false;
        ReleaseMouseCapture();
        if (_preview == null) return;

        var isTinyBox = (_preview.Tool is AnnotationTool.Mosaic or AnnotationTool.Blur
                         || AnnotationRenderer.IsShapeTool(_preview.Tool))
                        && Math.Abs(_preview.X2 - _preview.X1) < 2
                        && Math.Abs(_preview.Y2 - _preview.Y1) < 2;
        var dx = _preview.X2 - _preview.X1;
        var dy = _preview.Y2 - _preview.Y1;
        var isTinyArrow = _preview.Tool is AnnotationTool.Arrow or AnnotationTool.Line
                          && (dx * dx + dy * dy) < 36; // 距离小于 6 物理像素的点按不算有效箭头/直线，避免留下小尖角
        var tooSmall = isTinyBox || isTinyArrow;
        if (!tooSmall)
        {
            // 气泡图形：给出默认尾巴（指向图形左下方），之后可拖动尖端圆点调整指向
            if (AnnotationRenderer.IsCalloutTool(_preview.Tool))
            {
                var left = Math.Min(_preview.X1, _preview.X2);
                var top = Math.Min(_preview.Y1, _preview.Y2);
                var w = Math.Abs(_preview.X2 - _preview.X1);
                var h = Math.Abs(_preview.Y2 - _preview.Y1);
                var canvasW = _workBitmap?.Width ?? 1920;
                var canvasH = _workBitmap?.Height ?? 1080;
                _preview.TailX = (int)Math.Clamp(left - w * 0.15, 0, canvasW - 1);
                _preview.TailY = (int)Math.Clamp(top + h * 1.35, 0, canvasH - 1);
            }
            AddAction(_preview);
            // 新画的可编辑标注自动选中，立刻显示锚点可直接调整
            _selectedAction = _preview.Tool is AnnotationTool.Arrow or AnnotationTool.Line
                or AnnotationTool.Mosaic or AnnotationTool.Blur
                || AnnotationRenderer.IsShapeTool(_preview.Tool)
                ? _preview : null;
        }
        _preview = null;
        RenderCurrent();
    }

    private void AddAction(AnnotationAction action)
    {
        _actions.Add(action);
        _redoActions.Clear();
    }

    private static bool IsAncestor(Visual ancestor, DependencyObject? node)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // ==================== 工具栏事件 ====================

    private static readonly System.Windows.Media.Brush SelectHighlight =
        new SolidColorBrush(System.Windows.Media.Color.FromArgb(255, 10, 132, 255));

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        var btn = (Button)sender;
        var tag = btn.Tag?.ToString() ?? string.Empty;
        if (tag == "Undo")
        {
            Undo();
            return;
        }
        if (tag == "Redo")
        {
            Redo();
            return;
        }
        ActivateTool(tag);
    }

    /// <summary>激活工具：选区调整阶段点击工具会先进入标注阶段；标注阶段则直接切换工具</summary>
    private void ActivateTool(string tag)
    {
        // 「图形」按钮：打开/收起图形选择面板（面板里挑具体图形）
        if (tag == "Shape")
        {
            if (_stage == Stage.Adjust)
            {
                EnterEditing(AnnotationTool.Rect);
                ShowShapePanel();
                return;
            }
            if (_stage == Stage.Editing)
            {
                if (ShapePanel.Visibility == Visibility.Visible) HideShapePanel();
                else
                {
                    CommitTextInput();
                    ShowShapePanel();
                }
            }
            return;
        }

        if (!Enum.TryParse<AnnotationTool>(tag, out var tool)) return;
        if (_stage == Stage.Adjust)
        {
            EnterEditing(tool);
            return;
        }
        if (_stage == Stage.Editing)
        {
            _currentTool = tool;
            HighlightToolButton(tag);
            Cursor = tool == AnnotationTool.Text ? Cursors.IBeam
                : tool == AnnotationTool.Select ? Cursors.Arrow
                : tool == AnnotationTool.Freehand ? PencilCursor : Cursors.Cross;
            if (tool == AnnotationTool.Text)
            {
                // 再次点 T 收起小工具栏，点开则显示，避免关不掉
                if (TextOptionsBar.Visibility == Visibility.Visible) HideTextOptionsBar();
                else ShowTextOptionsBar();
                HideShapePanel();
            }
            else { CommitTextInput(); HideTextOptionsBar(); HideShapePanel(); }
        }
    }

    /// <summary>从图形面板选中某个图形</summary>
    private void ActivateShapeTool(AnnotationTool shape)
    {
        if (_stage == Stage.Adjust)
        {
            EnterEditing(shape);
            return;
        }
        if (_stage != Stage.Editing) return;
        _currentTool = shape;
        HideShapePanel();
        HighlightToolButton("Shape");
        UpdateShapeButtonTooltip(shape);
        Cursor = Cursors.Cross;
    }

    /// <summary>图形名称（用于提示气泡）</summary>
    private static string GetShapeName(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Rect => "矩形",
        AnnotationTool.RoundRect => "圆角矩形",
        AnnotationTool.Ellipse => "椭圆",
        AnnotationTool.Triangle => "三角形",
        AnnotationTool.Diamond => "菱形",
        AnnotationTool.Pentagon => "五边形",
        AnnotationTool.Hexagon => "六边形",
        AnnotationTool.Star => "五角星",
        AnnotationTool.BlockArrow => "箭头块",
        AnnotationTool.CalloutRect => "矩形气泡",
        AnnotationTool.CalloutEllipse => "椭圆气泡",
        _ => "图形"
    };

    /// <summary>在「图形」按钮的提示里显示当前使用的图形</summary>
    private void UpdateShapeButtonTooltip(AnnotationTool shape)
    {
        var btn = FindButtonByTag(ToolBar, "Shape");
        if (btn == null) return;
        btn.ToolTip = $"图形（当前：{GetShapeName(shape)}）\n点击展开图形面板\n" +
                      "矩形 / 圆角矩形 / 椭圆 / 三角形 / 菱形 / 五边形 / 六边形 / 五角星 / 箭头块 / 气泡\n" +
                      "快捷键 1 矩形、2 椭圆";
    }

    private void ShapeButton_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag?.ToString() ?? string.Empty;
        if (!Enum.TryParse<AnnotationTool>(tag, out var tool)) return;
        ActivateShapeTool(tool);
    }

    private void ShowShapePanel()
    {
        // 同一时间只显示一个浮动面板：打开图形面板时收起文字小工具栏
        HideTextOptionsBar();
        ShapePanel.Visibility = Visibility.Visible;
        PositionShapePanel();
    }

    private void HideShapePanel() => ShapePanel.Visibility = Visibility.Collapsed;

    /// <summary>图形面板定位在「图形」按钮上方（空间不够时放到下方）</summary>
    private void PositionShapePanel()
    {
        if (ShapePanel.Visibility != Visibility.Visible) return;
        ShapePanel.UpdateLayout();
        var btn = FindButtonByTag(ToolBar, "Shape");
        if (btn == null) return;
        var p = btn.TransformToVisual(RootGrid).Transform(new System.Windows.Point(0, 0));
        var barW = ShapePanel.ActualWidth > 0 ? ShapePanel.ActualWidth : 280;
        var barH = ShapePanel.ActualHeight > 0 ? ShapePanel.ActualHeight : 96;
        var left = Math.Clamp(p.X + btn.ActualWidth / 2 - barW / 2, 6, Math.Max(6, Width - barW - 6));
        var top = p.Y - barH - 6;
        if (top < 6) top = p.Y + btn.ActualHeight + 6;
        ShapePanel.Margin = new Thickness(left, top, 0, 0);
    }

    private void HighlightToolButton(string tag)
    {
        if (_currentToolButton != null)
            _currentToolButton.Background = System.Windows.Media.Brushes.Transparent;
        var btn = FindButtonByTag(ToolBar, tag);
        // 各类图形共用「图形」按钮，高亮它即可
        if (btn == null && Enum.TryParse<AnnotationTool>(tag, out var tool) &&
            AnnotationRenderer.IsShapeTool(tool))
            btn = FindButtonByTag(ToolBar, "Shape");
        if (btn != null)
        {
            btn.Background = SelectHighlight;
            _currentToolButton = btn;
        }
    }

    /// <summary>在可视树中按 Tag 查找按钮</summary>
    private static Button? FindButtonByTag(DependencyObject root, string tag)
    {
        if (root is Button b && b.Tag?.ToString() == tag) return b;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindButtonByTag(VisualTreeHelper.GetChild(root, i), tag);
            if (found != null) return found;
        }
        return null;
    }

    private void ColorButton_Click(object sender, RoutedEventArgs e) => SetCurrentColor((Button)sender);

    private void TextColorButton_Click(object sender, RoutedEventArgs e) => SetCurrentColor((Button)sender);

    /// <summary>统一切换标注颜色：主工具栏与文字小工具栏高亮同步、正在输入的文字与选中标注即时变色</summary>
    private void SetCurrentColor(Button btn)
    {
        var hex = btn.Tag?.ToString() ?? "#FFF22D2D";
        var argb = unchecked((int)Convert.ToUInt32(hex.Substring(1), 16));
        _currentColor = System.Drawing.Color.FromArgb(argb);
        HighlightColorButton(ref _currentColorButton, btn);
        HighlightColorButton(ref _currentTextColorButton, btn);
        if (TextInputBox.Visibility == Visibility.Visible) ApplyTextInputStyle();
        if (_selectedAction != null)
        {
            _selectedAction.Color = _currentColor;
            RenderCurrent();
        }
    }

    private static void HighlightColorButton(ref Button? slot, Button btn)
    {
        if (slot != null && !ReferenceEquals(slot, btn)) slot.BorderThickness = new Thickness(0);
        btn.BorderThickness = new Thickness(2);
        btn.BorderBrush = System.Windows.Media.Brushes.White;
        slot = btn;
    }

    private static System.Windows.Media.Color ToMediaColor(System.Drawing.Color c)
        => System.Windows.Media.Color.FromArgb(c.A, c.R, c.G, c.B);

    private double GetDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        return src?.CompositionTarget?.TransformToDevice.M11 is double d && d > 0 ? d : 1.0;
    }

    /// <summary>文字标注实际渲染所用物理像素字号</summary>
    private int TextFontSizePx() => Math.Clamp((int)Math.Round(_textFontSizeDip * GetDpiScale()), 6, 200);

    /// <summary>把当前颜色、字号应用到透明输入框，并按内容自适应宽高</summary>
    private void ApplyTextInputStyle()
    {
        var brush = new SolidColorBrush(ToMediaColor(_currentColor));
        TextInputBox.Foreground = brush;
        TextInputBox.CaretBrush = brush;
        TextInputBox.FontSize = _textFontSizeDip;
        ResizeTextInputBox();
    }

    /// <summary>输入框宽高完全跟随输入内容，不显示任何底色或边框</summary>
    private void ResizeTextInputBox()
    {
        if (TextInputBox.Visibility != Visibility.Visible) return;
        var text = string.IsNullOrEmpty(TextInputBox.Text) ? " " : TextInputBox.Text;
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var typeface = new Typeface(new System.Windows.Media.FontFamily(AnnotationRenderer.TextFontFamily),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var dpi = GetDpiScale();
        var maxW = 0.0;
        foreach (var line in lines)
        {
            var ft = new FormattedText(line, CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight,
                typeface, _textFontSizeDip, System.Windows.Media.Brushes.Black, dpi);
            if (ft.Width > maxW) maxW = ft.Width;
        }
        var maxAvail = Math.Max(_textFontSizeDip * 2, Width - _textTargetDip.X - 8);
        TextInputBox.Width = Math.Clamp(maxW + 6, _textFontSizeDip * 2, maxAvail);
        TextInputBox.Height = lines.Length * _textFontSizeDip * 1.35 + 4;
    }

    /// <summary>点击文字工具后在 T 按钮上方显示字号与颜色小工具栏</summary>
    private void ShowTextOptionsBar()
    {
        // 与图形面板互斥：打开文字小工具栏时收起图形面板，避免两个面板叠在一起
        HideShapePanel();
        TextOptionsBar.Visibility = Visibility.Visible;
        _updatingTextUi = true;
        TextFontSizeBox.Text = ((int)Math.Round(_textFontSizeDip)).ToString();
        _updatingTextUi = false;
        PositionTextOptionsBar();
    }

    private void HideTextOptionsBar() => TextOptionsBar.Visibility = Visibility.Collapsed;

    private void TextOptionsClose_Click(object sender, RoutedEventArgs e)
    {
        HideTextOptionsBar();
        if (_currentTool == AnnotationTool.Text) Cursor = Cursors.IBeam;
    }

    private void PositionTextOptionsBar()
    {
        if (TextOptionsBar.Visibility != Visibility.Visible) return;
        TextOptionsBar.UpdateLayout();
        var btn = FindButtonByTag(ToolBar, "Text");
        if (btn == null) return;
        var p = btn.TransformToVisual(RootGrid).Transform(new System.Windows.Point(0, 0));
        var barW = TextOptionsBar.ActualWidth > 0 ? TextOptionsBar.ActualWidth : 320;
        var barH = TextOptionsBar.ActualHeight > 0 ? TextOptionsBar.ActualHeight : 34;
        var left = Math.Clamp(p.X + btn.ActualWidth / 2 - barW / 2, 6, Math.Max(6, Width - barW - 6));
        var top = p.Y - barH - 6;
        if (top < 6) top = p.Y + btn.ActualHeight + 6;
        TextOptionsBar.Margin = new Thickness(left, top, 0, 0);
    }

    private void SetTextFontSize(double dip)
    {
        _textFontSizeDip = Math.Clamp(dip, 8, 96);
        _updatingTextUi = true;
        TextFontSizeBox.Text = ((int)Math.Round(_textFontSizeDip)).ToString();
        _updatingTextUi = false;
        if (TextInputBox.Visibility == Visibility.Visible) ApplyTextInputStyle();
        // 已完成的文字标注被选中时，改字号即时生效（不联动箭头粗细）
        if (_selectedAction is { Tool: AnnotationTool.Text } textAction)
        {
            textAction.TextFontSize = TextFontSizePx();
            AnnotationRenderer.UpdateTextBounds(textAction);
            RenderCurrent();
        }
    }

    private void TextSizeDelta_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(((Button)sender).Tag?.ToString(), out var delta))
            SetTextFontSize(_textFontSizeDip + delta);
    }

    private void TextFontSizeBox_GotFocus(object sender, RoutedEventArgs e)
        => TextFontSizeBox.SelectAll();

    private void TextFontSizeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_updatingTextUi) return;
        if (int.TryParse(TextFontSizeBox.Text.Trim(), out var value)) SetTextFontSize(value);
        else TextFontSizeBox.Text = ((int)Math.Round(_textFontSizeDip)).ToString();
    }

    private void TextFontSizeBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitTextFontSizeText();
            return;
        }
        // Esc 不拦截：交给窗口级处理，保证截图时按 Esc 能正常退出
    }

    private void CommitTextFontSizeText()
    {
        if (int.TryParse(TextFontSizeBox.Text.Trim(), out var value)) SetTextFontSize(value);
        else TextFontSizeBox.Text = ((int)Math.Round(_textFontSizeDip)).ToString();
    }

    private const int MinThickness = 1;
    private const int MaxThickness = 30;

    /// <summary>统一设置标注粗细并记住用户选择（滑块 / 数字输入 / 下拉共用）</summary>
    private void SetThickness(int value, bool persist = true)
    {
        value = Math.Clamp(value, MinThickness, MaxThickness);
        _thickness = value;
        // InitializeComponent 期间 Slider 的 Minimum 变更会提前触发 ValueChanged，
        // 此时后面的 ComboBox 还没创建完，直接访问会 NRE 导致整个截图窗口启动失败。
        if (ThicknessSlider == null || ThicknessBox == null || ThicknessList == null) return;
        _updatingThicknessUi = true;
        ThicknessSlider.Value = value;
        ThicknessBox.Text = value.ToString();
        _updatingThicknessUi = false;
        // 已有选中的标注时，粗细跟着实时变化（锚点也按比例重绘）
        if (_selectedAction != null && _selectedAction.Thickness != value)
        {
            _selectedAction.Thickness = value;
            RenderCurrent();
        }
        if (!persist) return;
        var cfg = AppState.Config ?? ConfigService.Load();
        cfg.AnnotationThickness = value;
        AppState.Config = cfg;
        ConfigService.Save(cfg);
    }

    private void CommitThicknessText()
    {
        if (int.TryParse(ThicknessBox.Text.Trim(), out var value))
            SetThickness(value);
        else
            ThicknessBox.Text = _thickness.ToString();
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingThicknessUi) return;
        SetThickness((int)Math.Round(e.NewValue));
    }

    private void ThicknessBox_GotFocus(object sender, RoutedEventArgs e)
    {
        ThicknessBox.SelectAll();
    }

    private void ThicknessBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_updatingThicknessUi) return;
        CommitThicknessText();
    }

    private void ThicknessBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitThicknessText();
            ThicknessPopup.IsOpen = false;
        }
        // Esc 不拦截：交给窗口级处理，保证截图时按 Esc 能正常退出
    }

    private void ThicknessDropBtn_Click(object sender, RoutedEventArgs e)
    {
        ThicknessPopup.IsOpen = true;
        ThicknessList.SelectedItem = null;
        foreach (var item in ThicknessList.Items)
        {
            if (item is System.Windows.Controls.ListBoxItem li &&
                li.Content?.ToString() == _thickness.ToString())
            {
                ThicknessList.SelectedItem = li;
                break;
            }
        }
    }

    private void ThicknessList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_updatingThicknessUi || ThicknessList.SelectedItem == null) return;
        var text = ThicknessList.SelectedItem is System.Windows.Controls.ListBoxItem item
            ? item.Content?.ToString() : ThicknessList.SelectedItem.ToString();
        if (int.TryParse(text, out var value))
            SetThickness(value);
        ThicknessPopup.IsOpen = false;
    }

    private void ShowTextInput(System.Windows.Point dip)
    {
        _textTargetDip = dip;
        TextInputBox.Margin = new Thickness(dip.X, dip.Y, 0, 0);
        TextInputBox.Text = string.Empty;
        ApplyTextInputStyle();
        TextInputBox.Visibility = Visibility.Visible;
        TextInputBox.Focus();
        Cursor = Cursors.IBeam;
    }

    private void TextInputBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => ResizeTextInputBox();

    /// <summary>提交当前文字输入为可拖动的文字标注；空白输入直接收起</summary>
    private void CommitTextInput()
    {
        if (TextInputBox.Visibility != Visibility.Visible) return;
        var text = TextInputBox.Text.Trim();
        TextInputBox.Visibility = Visibility.Collapsed;
        TextInputBox.Text = string.Empty;
        if (text.Length > 0)
        {
            var phys = ToPhysicalPixel(_textTargetDip);
            var action = new AnnotationAction
            {
                Tool = AnnotationTool.Text, X1 = phys.X, Y1 = phys.Y,
                Text = text, Color = _currentColor, Thickness = _thickness,
                TextFontSize = TextFontSizePx()
            };
            AnnotationRenderer.UpdateTextBounds(action);
            AddAction(action);
            _selectedAction = action; // 提交后自动选中，可直接调字号/颜色或拖动
            RenderCurrent();
        }
        if (_currentTool == AnnotationTool.Text) Cursor = Cursors.IBeam;
    }

    private void TextInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Enter 提交（Shift+Enter 换行输入多行文字）
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            CommitTextInput();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TextInputBox.Visibility = Visibility.Collapsed;
            TextInputBox.Text = string.Empty;
            if (_currentTool == AnnotationTool.Text) Cursor = Cursors.IBeam;
        }
    }

    private void Undo()
    {
        if (_stage == Stage.Adjust || _actions.Count == 0) return;
        var last = _actions[^1];
        _actions.RemoveAt(_actions.Count - 1);
        _redoActions.Add(last);
        if (ReferenceEquals(_selectedAction, last)) _selectedAction = null;
        if (last.Tool == AnnotationTool.Number) ResyncNumberSeed();
        RenderCurrent();
    }

    private void Redo()
    {
        if (_stage == Stage.Adjust || _redoActions.Count == 0) return;
        var a = _redoActions[^1];
        _redoActions.RemoveAt(_redoActions.Count - 1);
        _actions.Add(a);
        if (a.Tool == AnnotationTool.Number && a.Number > _numberSeed) _numberSeed = a.Number;
        RenderCurrent();
    }

    private void ResyncNumberSeed()
    {
        _numberSeed = 0;
        foreach (var a in _actions)
            if (a.Tool == AnnotationTool.Number && a.Number > _numberSeed)
                _numberSeed = a.Number;
    }

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        var tag = ((Button)sender).Tag?.ToString() ?? string.Empty;
        switch (tag)
        {
            case "Cancel":
                OnCancelled();
                break;
            case "Copy":
                CopyToClipboardAndFinish();
                break;
            case "Save":
                SaveResult();
                break;
            case "Pin":
            case "Translate":
                ActionRequested?.Invoke(this, new CaptureActionEventArgs(tag, BuildResult(), GetSelectionPhysicalRect()));
                Finish();
                break;
            case "Scroll":
                RequestScrollCapture();
                break;
            case "Ocr":
                RequestOcr();
                break;
        }
    }

    /// <summary>对当前选区（含标注）发起文字识别：交给 App 做 OCR 并弹出识别结果窗</summary>
    private void RequestOcr()
    {
        if (_stage == Stage.Selecting) return;
        ActionRequested?.Invoke(this, new CaptureActionEventArgs("Ocr", BuildResult()));
        Finish();
    }

    /// <summary>发起滚动长截图：校验选区后交给 App 编排（隐藏遮罩 → 用户手动滚动拼接）</summary>
    private void RequestScrollCapture()
    {
        if (_stage == Stage.Selecting) return;
        var phys = GetSelectionPhysicalRect();
        if (phys.Width < 60 || phys.Height < ScrollCaptureService.MinSelectionHeight)
        {
            WinMessageBox.Show(
                $"选区太小（{phys.Width}×{phys.Height}）。滚动长截图需要较高的选区，" +
                $"建议高度至少 {ScrollCaptureService.MinSelectionHeight} 像素，否则相邻两帧可能没有重叠。",
                "滚动长截图", WinButton.OK, WinImage.Information);
            return;
        }
        ScrollCaptureRequested?.Invoke(this, new ScrollCaptureRequestEventArgs(phys, InitialForegroundWindow));
    }

    /// <summary>外部流程（滚动长截图）结束时强制关闭遮罩</summary>
    public void CloseExternal()
    {
        try { Finish(); } catch { /* ignore */ }
    }

    private void CopyToClipboardAndFinish()
    {
        ClipboardWriteResult? result = null;
        Exception? error = null;
        try
        {
            using var bmp = BuildResult();
            RecordCaptureHistory(bmp);
            result = ClipboardHelper.SetImage(bmp);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        Finish(); // 无论复制结果如何，遮罩都要关闭
        if (error != null)
            WinMessageBox.Show("复制到剪贴板失败：" + error.Message, "锐截", WinButton.OK, WinImage.Error);
        else if (result != null && !result.Success)
            WinMessageBox.Show(result.FriendlyMessage, "锐截", WinButton.OK, WinImage.Information);
    }

    private System.Drawing.Bitmap BuildResult()
    {
        EnsureWorkBitmap();
        return AnnotationRenderer.Render(_workBitmap!, _actions);
    }

    /// <summary>确认（Enter / 双击）时按「截图后默认动作」设置执行（P0-5）</summary>
    private void ConfirmAction()
    {
        var action = (AppState.Config?.DefaultCaptureAction ?? string.Empty).Trim();
        switch (action)
        {
            case "Copy":
                CopyToClipboardAndFinish();
                return;
            case "Save":
                if (AppState.Config?.AutoSaveEnabled == true) SaveResultAuto();
                else SaveResult();
                return;
            case "Pin":
            case "Translate":
            case "Ocr":
            case "OcrCopy":
                CommitAndRaise(action);
                return;
            default:
                CopyToClipboardAndFinish();
                return;
        }
    }

    /// <summary>按默认动作结束本次截图并交给主程序（贴图 / 翻译 / 文字识别）</summary>
    private void CommitAndRaise(string action)
    {
        var result = BuildResult();
        RecordCaptureHistory(result);
        ActionRequested?.Invoke(this, new CaptureActionEventArgs(action, result, GetSelectionPhysicalRect()));
        Finish();
    }

    /// <summary>保存到自动保存目录，不弹另存为；文件名与格式按设置（P0-5）</summary>
    private void SaveResultAuto()
    {
        try
        {
            using var bmp = BuildResult();
            RecordCaptureHistory(bmp);
            var path = CaptureExport.SaveToAutoFolder(bmp);
            ShowCaptureToast("已保存：" + System.IO.Path.GetFileName(path));
            Finish();
        }
        catch (Exception ex)
        {
            WinMessageBox.Show("保存失败：" + ex.Message, "锐截", WinButton.OK, WinImage.Error);
        }
    }

    /// <summary>记录到最近截图历史（P0-4），失败不影响主流程</summary>
    private static void RecordCaptureHistory(System.Drawing.Bitmap result)
    {
        try { CaptureHistoryService.Add(result); } catch { /* 历史记录失败忽略 */ }
    }

    /// <summary>截图内轻提示（1.6 秒后自动隐藏）</summary>
    private void ShowCaptureToast(string text)
    {
        if (CaptureToast == null) return;
        CaptureToastText.Text = text;
        CaptureToast.Visibility = Visibility.Visible;
        if (_toastTimer == null)
        {
            _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer!.Stop();
                CaptureToast.Visibility = Visibility.Collapsed;
            };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    /// <summary>复制鼠标处的像素色值（P0-7）：hex=true 复制 #RRGGBB，否则复制 RGB(r, g, b)</summary>
    private void CopyPixelColor(bool hex)
    {
        if (_fullScreenBitmap == null)
        {
            ShowCaptureToast("底图尚未就绪，稍后再试");
            return;
        }
        var p = Mouse.GetPosition(this);
        var phys = DipToPhysicalPoint(p);
        var bx = Math.Clamp(phys.X - _physicalBounds.X, 0, _fullScreenBitmap.Width - 1);
        var by = Math.Clamp(phys.Y - _physicalBounds.Y, 0, _fullScreenBitmap.Height - 1);
        var c = _fullScreenBitmap.GetPixel(bx, by);
        var text = hex ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"RGB({c.R}, {c.G}, {c.B})";
        try
        {
            ClipboardHelper.SetText(text);
            ShowCaptureToast("已复制色值 " + text);
        }
        catch (Exception ex)
        {
            ShowCaptureToast("复制失败：" + ex.Message);
        }
    }

    /// <summary>复制当前选区尺寸（P0-7）</summary>
    private void CopySelectionSize()
    {
        if (_stage is not (Stage.Adjust or Stage.Editing))
        {
            ShowCaptureToast("请先完成框选，再复制尺寸");
            return;
        }
        var phys = GetSelectionPhysicalRect();
        var text = $"{phys.Width} × {phys.Height}";
        try
        {
            ClipboardHelper.SetText(text);
            ShowCaptureToast("已复制尺寸 " + text);
        }
        catch (Exception ex)
        {
            ShowCaptureToast("复制失败：" + ex.Message);
        }
    }

    /// <summary>复制当前选区坐标（物理像素）；未完成框选时复制光标坐标（P0-7）</summary>
    private void CopySelectionPosition()
    {
        string text;
        if (_stage is Stage.Adjust or Stage.Editing)
        {
            var phys = GetSelectionPhysicalRect();
            text = $"{phys.X},{phys.Y},{phys.Width},{phys.Height}";
        }
        else
        {
            var p = DipToPhysicalPoint(Mouse.GetPosition(this));
            text = $"{p.X},{p.Y}";
        }
        try
        {
            ClipboardHelper.SetText(text);
            ShowCaptureToast("已复制坐标 " + text);
        }
        catch (Exception ex)
        {
            ShowCaptureToast("复制失败：" + ex.Message);
        }
    }

    /// <summary>把当前选区保存为固定区域预设（P0-3），之后可从托盘一键重新截取</summary>
    private void SaveRegionPreset()
    {
        if (_stage is not (Stage.Adjust or Stage.Editing))
        {
            ShowCaptureToast("请先完成框选或调整选区，再保存固定区域");
            return;
        }
        try
        {
            var cfg = AppState.Config ?? ConfigService.Load();
            var rect = GetSelectionPhysicalRect();
            var name = $"区域 {cfg.CaptureRegions.Count + 1}";
            cfg.CaptureRegions.Add(new SharpCapture.Models.CaptureRegionPreset
            {
                Name = name,
                X = rect.X,
                Y = rect.Y,
                Width = rect.Width,
                Height = rect.Height,
                ScreenX = _physicalBounds.X,
                ScreenY = _physicalBounds.Y,
                ScreenWidth = _physicalBounds.Width,
                ScreenHeight = _physicalBounds.Height
            });
            AppState.Config = cfg;
            ConfigService.Save(cfg);
            ShowCaptureToast($"已保存固定区域「{name}」，可从托盘一键截取");
        }
        catch (Exception ex)
        {
            ShowCaptureToast("保存固定区域失败：" + ex.Message);
        }
    }

    private void SaveResult()
    {
        // 保存格式按设置（P0-12）：PNG / JPG / BMP，扩展名与真实编码保持一致
        var format = AppState.Config?.SaveFormat;
        var ext = CaptureExport.GetExtension(format);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = CaptureExport.GetDialogFilter(format),
            FileName = $"SharpCapture_{DateTime.Now:yyyyMMdd_HHmmss}{ext}"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            using var bmp = BuildResult();
            RecordCaptureHistory(bmp);
            CaptureExport.Save(bmp, dlg.FileName, format);
            Finish();
        }
        catch (Exception ex)
        {
            WinMessageBox.Show("保存失败：" + ex.Message, "锐截", WinButton.OK, WinImage.Error);
        }
    }

    // ==================== 快捷键 ====================

    /// <summary>
    /// 窗口级快捷键优先在 PreviewKeyDown 处理：焦点停在工具栏按钮、粗细/字号输入框时，
    /// Ctrl+S / Ctrl+C / Enter 仍能生效（不会因文本框提前吞键或旧焦点判断而失效）。
    /// </summary>
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) return; // Esc 交给 Window_KeyDown / 输入框自身处理

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var inTextInput = TextInputBox.Visibility == Visibility.Visible && TextInputBox.IsKeyboardFocusWithin;
        var inToolInput = ThicknessBox.IsKeyboardFocusWithin || TextFontSizeBox.IsKeyboardFocusWithin;

        if (ctrl)
        {
            // 正在输入标注文字：Ctrl+C 等留给输入框内文字编辑
            if (inTextInput) return;
            switch (e.Key)
            {
                case Key.S:
                    if (_stage == Stage.Selecting) return;
                    e.Handled = true;
                    ActionButton_Click(SaveButtonProxy(), new RoutedEventArgs());
                    return;
                case Key.C:
                    if (_stage == Stage.Selecting) return;
                    e.Handled = true;
                    CopyToClipboardAndFinish();
                    return;
                case Key.Z:
                    if (inToolInput) return;
                    if (_stage == Stage.Editing) { e.Handled = true; Undo(); }
                    return;
                case Key.Y:
                    if (inToolInput) return;
                    if (_stage == Stage.Editing) { e.Handled = true; Redo(); }
                    return;
            }
            return;
        }

        // Enter：焦点停在工具栏按钮上时也不会误触按钮，按当前阶段确认
        if (e.Key == Key.Enter && !inTextInput && !inToolInput &&
            (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            if (_stage == Stage.Selecting)
            {
                e.Handled = true;
                SelectFullScreen();
            }
            else if (_stage == Stage.Adjust || _stage == Stage.Editing)
            {
                e.Handled = true;
                ConfirmAction();
            }
        }
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (TextInputBox.Visibility == Visibility.Visible)
            {
                TextInputBox.Visibility = Visibility.Collapsed;
                TextInputBox.Text = string.Empty;
                if (_currentTool == AnnotationTool.Text) Cursor = Cursors.IBeam;
                return;
            }
            OnCancelled();
            return;
        }

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        // 正在文字输入：除 Esc 外不响应窗口级快捷键（避免把输入的字符当作工具键/触发滚动长截图）
        if (TextInputBox.Visibility == Visibility.Visible && TextInputBox.IsKeyboardFocusWithin)
            return;
        // 正在输入/选择粗细或文字字号：数字键不能被当成工具快捷键（Esc 已在上面优先处理）
        if (ThicknessBox.IsKeyboardFocusWithin || ThicknessPopup.IsOpen ||
            TextFontSizeBox.IsKeyboardFocusWithin)
            return;

        // 取色 / 尺寸 / 坐标复制（P0-7）：H 复制 HEX、R 复制 RGB、S 复制尺寸、Z 复制坐标
        if (!ctrl)
        {
            switch (e.Key)
            {
                case Key.H:
                    e.Handled = true;
                    CopyPixelColor(hex: true);
                    return;
                case Key.R:
                    e.Handled = true;
                    CopyPixelColor(hex: false);
                    return;
                case Key.S:
                    e.Handled = true;
                    CopySelectionSize();
                    return;
                case Key.Z:
                    e.Handled = true;
                    CopySelectionPosition();
                    return;
            }
        }

        if (_stage == Stage.Selecting)
        {
            // 拖拽中不响应窗口级快捷键（此时 Alt/Shift 用于选框约束）
            if (_isSelecting) return;
            // 尚未框选时按 Enter：直接选中整个屏幕
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SelectFullScreen();
                return;
            }
            // Space：一键截取触发截图前的前台窗口
            if (e.Key == Key.Space)
            {
                e.Handled = true;
                SelectForegroundWindow();
                return;
            }
            // Alt：穿透到鼠标下的下一层窗口
            if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
            {
                e.Handled = true;
                CycleWindowHover(1);
                return;
            }
            return;
        }

        if (_stage == Stage.Adjust)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ConfirmAction();
                return;
            }
            if (e.Key == Key.L)
            {
                e.Handled = true;
                RequestScrollCapture();
                return;
            }
            if (e.Key == Key.O)
            {
                e.Handled = true;
                RequestOcr();
                return;
            }
            if (e.Key == Key.P)
            {
                e.Handled = true;
                SaveRegionPreset();
                return;
            }
            if (ctrl && e.Key == Key.Z)
            {
                Undo();
                return;
            }
            if (ctrl && e.Key == Key.Y)
            {
                Redo();
                return;
            }
            if (e.Key == Key.D0)
            {
                ActivateTool("Blur");
                return;
            }
            if (e.Key >= Key.D1 && e.Key <= Key.D9)
            {
                ActivateTool(ToolTags[e.Key - Key.D1]);
                return;
            }
            return;
        }

        // Editing
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            // 标注阶段按 Enter 同样确认；默认动作由设置决定（文字输入框内的 Enter 由输入框自己处理，不会冒泡到这里）
            e.Handled = true;
            ConfirmAction();
        }
        else if (e.Key == Key.L)
        {
            e.Handled = true;
            RequestScrollCapture();
        }
        else if (e.Key == Key.O)
        {
            e.Handled = true;
            RequestOcr();
        }
        else if (e.Key == Key.P)
        {
            e.Handled = true;
            SaveRegionPreset();
        }
        else if (e.Key == Key.Z && ctrl)
        {
            Undo();
        }
        else if (e.Key == Key.Y && ctrl)
        {
            Redo();
        }
        else if (e.Key == Key.C && ctrl)
        {
            ActionButton_Click(CopyButtonProxy(), new RoutedEventArgs());
        }
        else if (e.Key == Key.S && ctrl)
        {
            ActionButton_Click(SaveButtonProxy(), new RoutedEventArgs());
        }
        else if (e.Key == Key.Delete && _selectedAction != null)
        {
            // 删除当前选中的标注（箭头/直线/矩形/椭圆/马赛克/模糊），可撤销
            e.Handled = true;
            var idx = _actions.IndexOf(_selectedAction);
            if (idx >= 0)
            {
                _actions.RemoveAt(idx);
                _redoActions.Add(_selectedAction);
                if (_selectedAction.Tool == AnnotationTool.Number) ResyncNumberSeed();
            }
            _selectedAction = null;
            _anchorEditMode = AnchorEditMode.None;
            RenderCurrent();
        }
        else if (e.Key == Key.V)
        {
            ActivateTool("Select");
        }
        else if (e.Key == Key.D0)
        {
            ActivateTool("Blur");
        }
        else if (e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            ActivateTool(ToolTags[e.Key - Key.D1]);
        }
    }

    private void SelectFullScreen()
    {
        EnterAdjust(0, 0, ActualWidth, ActualHeight);
    }

    /// <summary>快捷键复用的按钮代理（仅取 Tag，不参与交互树）</summary>
    private Button CopyButtonProxy() => new() { Tag = "Copy" };
    private Button SaveButtonProxy() => new() { Tag = "Save" };

    // ==================== 工具栏定位与结束 ====================

    private void PositionToolbar()
    {
        ToolBar.UpdateLayout();

        // 用户已手动拖开工具栏时：调整选区、切换工具都不再把它拽回原位
        if (_toolbarManuallyMoved)
        {
            ApplyToolbarPosition(ToolBar.Margin.Left, ToolBar.Margin.Top);
            return;
        }

        var toolWidth = ToolBar.ActualWidth > 0 ? ToolBar.ActualWidth : 600;
        var toolHeight = ToolBar.ActualHeight > 0 ? ToolBar.ActualHeight : 80;
        var (left, top) = FindSmartDockPosition(toolWidth, toolHeight);
        ApplyToolbarPosition(left, top);
    }

    /// <summary>从候选方位中挑一个不越界、遮挡选区内容最少的停靠位置。</summary>
    private (double Left, double Top) FindSmartDockPosition(double toolW, double toolH)
    {
        const double gap = 6;
        const double innerPad = 8;
        var selL = _selTopLeftDip.X;
        var selT = _selTopLeftDip.Y;
        var selR = selL + _selWidthDip;
        var selB = selT + _selHeightDip;
        var selCx = selL + _selWidthDip / 2;
        var selCy = selT + _selHeightDip / 2;

        // 候选顺序同时作为同分时的优先顺序：下 > 上 > 右 > 左 > 选区内部下角 > 选区内部上角
        var candidates = new (double X, double Y, int Priority)[]
        {
            (selCx - toolW / 2, selB + gap, 0),
            (selCx - toolW / 2, selT - toolH - gap, 1),
            (selR + gap, selCy - toolH / 2, 2),
            (selL - toolW - gap, selCy - toolH / 2, 3),
            (selR - toolW - innerPad, selB - toolH - innerPad, 4),
            (selL + innerPad, selB - toolH - innerPad, 5),
            (selR - toolW - innerPad, selT + innerPad, 6),
            (selL + innerPad, selT + innerPad, 7)
        };

        var bestScore = double.MaxValue;
        var bestX = 0.0;
        var bestY = 0.0;
        var maxLeft = Math.Max(0, ActualWidth - toolW);
        var maxTop = Math.Max(0, ActualHeight - toolH);
        var toolArea = Math.Max(1, toolW * toolH);

        foreach (var (rawX, rawY, priority) in candidates)
        {
            var x = Math.Clamp(rawX, 0, maxLeft);
            var y = Math.Clamp(rawY, 0, maxTop);

            // 需要被推回屏幕内的距离越大，越说明这个方位本来就不放得下
            var shift = Math.Abs(x - rawX) + Math.Abs(y - rawY);

            // 工具栏盖住选区的面积比例（衡量挡掉了多少截图内容）
            var overlapW = Math.Max(0, Math.Min(x + toolW, selR) - Math.Max(x, selL));
            var overlapH = Math.Max(0, Math.Min(y + toolH, selB) - Math.Max(y, selT));
            var overlapRatio = (overlapW * overlapH) / toolArea;

            var score = overlapRatio * 100000 + shift * 50 + priority * 2;
            if (score < bestScore)
            {
                bestScore = score;
                bestX = x;
                bestY = y;
            }
        }

        return (bestX, bestY);
    }

    private void ApplyToolbarPosition(double left, double top)
    {
        ToolBar.UpdateLayout();
        var toolWidth = ToolBar.ActualWidth > 0 ? ToolBar.ActualWidth : 600;
        var toolHeight = ToolBar.ActualHeight > 0 ? ToolBar.ActualHeight : 80;
        var clampedLeft = Math.Clamp(left, 0, Math.Max(0, ActualWidth - toolWidth));
        var clampedTop = Math.Clamp(top, 0, Math.Max(0, ActualHeight - toolHeight));
        ToolBar.Margin = new Thickness(clampedLeft, clampedTop, 0, 0);
        if (TextOptionsBar.Visibility == Visibility.Visible) PositionTextOptionsBar();
        if (ShapePanel.Visibility == Visibility.Visible) PositionShapePanel();
    }

    private void ResetToolbarToSmartDock()
    {
        _toolbarDragging = false;
        _toolbarManuallyMoved = false;
        if (ToolBar.IsMouseCaptured) ToolBar.ReleaseMouseCapture();
        PositionToolbar();
    }

    private void ToolBarAutoDock_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ResetToolbarToSmartDock();
    }

    private void ToolBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // 只允许从把手或工具栏自身的留白处起拖，不影响按钮、滑块、数字输入框和下拉列表
        var isGrip = IsAncestor(ToolBarDragGrip, e.OriginalSource as DependencyObject);
        var isToolbarSurface = ReferenceEquals(e.OriginalSource, ToolBar)
                               || ReferenceEquals(e.OriginalSource, ToolBarRootPanel)
                               || ReferenceEquals(e.OriginalSource, ToolBarRow1)
                               || ReferenceEquals(e.OriginalSource, ToolBarRow2);
        if (!isGrip && !isToolbarSurface) return;

        e.Handled = true;

        // 双击把手或留白处直接恢复智能停靠
        if (e.ClickCount >= 2)
        {
            ResetToolbarToSmartDock();
            return;
        }

        ToolBar.UpdateLayout();
        var mouse = e.GetPosition(this);
        _toolbarDragging = true;
        _toolbarManuallyMoved = true;
        _toolbarDragGrabOffset = new System.Windows.Point(mouse.X - ToolBar.Margin.Left, mouse.Y - ToolBar.Margin.Top);
        ToolBar.CaptureMouse();
    }

    private void ToolBar_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_toolbarDragging) return;
        var mouse = e.GetPosition(this);
        ApplyToolbarPosition(mouse.X - _toolbarDragGrabOffset.X, mouse.Y - _toolbarDragGrabOffset.Y);
        e.Handled = true;
    }

    private void ToolBar_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_toolbarDragging || e.ChangedButton != MouseButton.Left) return;
        _toolbarDragging = false;
        if (ToolBar.IsMouseCaptured) ToolBar.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ToolBar_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _toolbarDragging = false;
    }

    private void OnCancelled()
    {
        Cancelled?.Invoke(this, EventArgs.Empty);
        Finish();
    }

    /// <summary>关闭并释放位图资源；App 层通过 Closed 事件清理引用</summary>
    private void Finish()
    {
        Close();
        _workBitmap?.Dispose();
        _fullScreenBitmap?.Dispose();
        PreCapturedBitmap?.Dispose();
        PreCapturedBitmap = null;
        _workBitmap = null;
        _fullScreenBitmap = null;
    }
}

/// <summary>截图操作请求参数</summary>
public sealed class CaptureActionEventArgs : EventArgs
{
    /// <summary>"Pin" 或 "Translate"</summary>
    public string Action { get; }
    /// <summary>最终合成图（含标注），所有权已移交，接收方负责释放</summary>
    public System.Drawing.Bitmap Image { get; }
    /// <summary>选区在整屏中的物理像素矩形（供贴图精准显示在原截屏位置）</summary>
    public System.Drawing.Rectangle? PhysicalRegion { get; }

    public CaptureActionEventArgs(string action, System.Drawing.Bitmap image,
        System.Drawing.Rectangle? physicalRegion = null)
    {
        Action = action;
        Image = image;
        PhysicalRegion = physicalRegion;
    }
}

/// <summary>滚动长截图请求参数</summary>
public sealed class ScrollCaptureRequestEventArgs : EventArgs
{
    /// <summary>选区（物理像素，整屏坐标）</summary>
    public System.Drawing.Rectangle PhysicalRegion { get; }

    /// <summary>打开遮罩前的前台窗口句柄（目标窗口兜底）</summary>
    public IntPtr InitialForeground { get; }

    public ScrollCaptureRequestEventArgs(System.Drawing.Rectangle physicalRegion, IntPtr initialForeground)
    {
        PhysicalRegion = physicalRegion;
        InitialForeground = initialForeground;
    }
}
