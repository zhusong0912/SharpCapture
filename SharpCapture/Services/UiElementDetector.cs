using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace SharpCapture.Services;

/// <summary>智能框选识别到的 UI 元素层级（从外到内）</summary>
public enum UiElementLevel
{
    Window = 0,       // 窗口
    MainRegion = 1,   // 主区域
    ContentArea = 2,  // 内容区
    Card = 3,         // 卡片
    Chart = 4,        // 图表 / 视觉内容
    Control = 5       // 元素 / 控件（按钮、输入框等）
}

/// <summary>一个可被智能框选命中的 UI 元素（物理屏幕坐标）</summary>
public sealed class UiElementCandidate
{
    public UiElementLevel Level { get; init; }
    public System.Drawing.Rectangle Bounds { get; init; }
    public string Name { get; init; } = string.Empty;
    public string LevelName => UiElementDetector.GetLevelName(Level);
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? LevelName : $"{LevelName} · {Name}";
}

/// <summary>
/// 智能 UI 元素识别：在截图框选阶段根据鼠标物理坐标识别 UI 层级
/// （窗口 → 主区域 → 内容区 → 卡片 → 图表/控件）。
/// 主路径用 Windows UI Automation 沿目标窗口向下查找包含鼠标点的子元素；
/// 对不暴露 UIA 的传统应用退化为 Win32 子窗口枚举；全部失败时只返回窗口级，不影响原有按窗口框选。
/// </summary>
public static class UiElementDetector
{
    /// <summary>单次识别的时间预算：超时即停止向下扫描并返回已有层级，避免大表格等复杂界面拖垮性能</summary>
    private const int UiaDetectionBudgetMs = 180;
    /// <summary>每层最多检查的子元素数量（超出则停止该层扫描）</summary>
    private const int MaxChildrenPerLevel = 300;

    public static string GetLevelName(UiElementLevel level) => level switch
    {
        UiElementLevel.Window => "窗口",
        UiElementLevel.MainRegion => "主区域",
        UiElementLevel.ContentArea => "内容区",
        UiElementLevel.Card => "卡片",
        UiElementLevel.Chart => "图表",
        _ => "元素"
    };

    private sealed class RawElement
    {
        public System.Drawing.Rectangle Bounds;
        public int ControlTypeId;
        public string Name = string.Empty;
    }

    // UIA ControlType.Id 常量（避免跨版本引用静态对象比较差异）
    private const int CtButton = 50000;
    private const int CtCheckBox = 50002;
    private const int CtComboBox = 50003;
    private const int CtEdit = 50004;
    private const int CtHyperlink = 50005;
    private const int CtImage = 50006;
    private const int CtListItem = 50007;
    private const int CtList = 50008;
    private const int CtMenu = 50009;
    private const int CtMenuBar = 50010;
    private const int CtMenuItem = 50011;
    private const int CtProgressBar = 50012;
    private const int CtRadioButton = 50013;
    private const int CtScrollBar = 50014;
    private const int CtSlider = 50015;
    private const int CtSpinner = 50016;
    private const int CtStatusBar = 50017;
    private const int CtTab = 50018;
    private const int CtTabItem = 50019;
    private const int CtText = 50020;
    private const int CtToolBar = 50021;
    private const int CtToolTip = 50022;
    private const int CtTree = 50023;
    private const int CtTreeItem = 50024;
    private const int CtCustom = 50025;
    private const int CtGroup = 50026;
    private const int CtThumb = 50027;
    private const int CtDataGrid = 50028;
    private const int CtDataItem = 50029;
    private const int CtDocument = 50030;
    private const int CtWindow = 50032;
    private const int CtPane = 50033;
    private const int CtHeader = 50034;
    private const int CtHeaderItem = 50035;
    private const int CtTable = 50036;
    private const int CtTitleBar = 50037;
    private const int CtSeparator = 50038;
    private const int CtAppBar = 50040;

    /// <summary>
    /// 识别物理屏幕坐标 (screenX, screenY) 处的 UI 元素层级链（从窗口到最深层）。
    /// windows 可传入已有候选窗口列表避免重复枚举。
    /// </summary>
    public static List<UiElementCandidate> DetectAt(
        int screenX, int screenY, System.Drawing.Rectangle virtualBounds,
        IReadOnlyList<WindowCandidate>? windows = null,
        CancellationToken ct = default)
    {
        var chain = new List<UiElementCandidate>();
        var deadlineTicks = Environment.TickCount64 + UiaDetectionBudgetMs;
        try
        {
            if (ct.IsCancellationRequested) return chain;
            WindowCandidate? top = null;
            if (windows != null)
            {
                foreach (var w in windows)
                {
                    var r = w.Bounds;
                    if (screenX >= r.Left && screenX < r.Right && screenY >= r.Top && screenY < r.Bottom)
                    {
                        top = w;
                        break;
                    }
                }
            }
            if (top == null)
            {
                var cands = WindowDetector.GetCandidatesAt(screenX, screenY);
                if (cands.Count > 0) top = cands[0];
            }
            if (top == null) return chain;

            var windowBounds = System.Drawing.Rectangle.Intersect(top.Bounds, virtualBounds);
            if (windowBounds.Width < 8 || windowBounds.Height < 8) return chain;

            chain.Add(new UiElementCandidate
            {
                Level = UiElementLevel.Window,
                Bounds = windowBounds,
                Name = top.DisplayName
            });

            // 主路径：UI Automation 沿窗口向下匹配包含鼠标点的子元素
            var uia = CollectUiaChain(top.Hwnd, screenX, screenY, windowBounds, ct, deadlineTicks);
            if (uia.Count > 0)
                MergeUiaChain(chain, uia, windowBounds, virtualBounds);

            // 回退：传统 Win32 子窗口（UIA 无结果时）
            if (chain.Count <= 1 && !ct.IsCancellationRequested)
                CollectWin32Chain(top.Hwnd, screenX, screenY, chain, windowBounds, virtualBounds, ct, deadlineTicks);
        }
        catch
        {
            // 识别失败安全回退：返回已有链（至少窗口级）
        }
        return chain;
    }

    // ==================== UIA 采集 ====================

    /// <summary>
    /// 沿 UIA 树向下查找包含鼠标点的子元素。
    /// 关键：用 TreeWalker 逐个遍历子元素（而不是 FindAll 一次性物化全部子元素），
    /// 并限制每层扫描数量与总时间预算；遇到表格/列表/树等大容器时不再继续枚举其子项，
    /// 防止「11767 条记录的表格」之类界面一次性枚举上万行导致程序未响应。
    /// </summary>
    private static List<RawElement> CollectUiaChain(
        IntPtr hwnd, int screenX, int screenY, System.Drawing.Rectangle windowBounds,
        CancellationToken ct, long deadlineTicks)
    {
        var result = new List<RawElement>();
        AutomationElement? root;
        try { root = AutomationElement.FromHandle(hwnd); }
        catch { return result; }
        if (root == null) return result;

        var walker = TreeWalker.ControlViewWalker;
        var current = root;
        var guard = 0;
        while (guard++ < 12)
        {
            if (ct.IsCancellationRequested || Environment.TickCount64 > deadlineTicks) break;

            AutomationElement? next = null;
            var bestArea = long.MaxValue;
            var bestRect = System.Drawing.Rectangle.Empty;

            AutomationElement? child;
            try { child = walker.GetFirstChild(current); }
            catch { break; }

            var scanned = 0;
            while (child != null && scanned < MaxChildrenPerLevel)
            {
                if (ct.IsCancellationRequested || Environment.TickCount64 > deadlineTicks) break;
                scanned++;

                AutomationElement? nextSibling = null;
                try { nextSibling = walker.GetNextSibling(child); }
                catch { nextSibling = null; }

                try
                {
                    var offscreen = false;
                    try { offscreen = child.Current.IsOffscreen; } catch { offscreen = true; }
                    if (!offscreen && TryGetBounds(child, out var r) &&
                        screenX >= r.Left && screenX < r.Right && screenY >= r.Top && screenY < r.Bottom)
                    {
                        var area = (long)r.Width * r.Height;
                        if (area < bestArea)
                        {
                            bestArea = area;
                            next = child;
                            bestRect = r;
                        }
                    }
                }
                catch
                {
                    // 单个子元素读取失败不影响后续
                }
                child = nextSibling;
            }

            if (next == null || bestRect.Width <= 0 || bestRect.Height <= 0) break;
            if (bestRect == windowBounds) break; // 与窗口本身同大小，不再重复

            var typeId = TryGetControlTypeId(next);
            result.Add(new RawElement
            {
                Bounds = bestRect,
                ControlTypeId = typeId,
                Name = TryGetName(next)
            });

            // 表格 / 列表 / 树等大容器：本身已作为候选层级，不再继续展开其成千上万的子项
            if (typeId == CtDataGrid || typeId == CtTable || typeId == CtList || typeId == CtTree)
                break;

            current = next;
        }
        return result;
    }

    private static bool TryGetBounds(AutomationElement el, out System.Drawing.Rectangle rect)
    {
        rect = System.Drawing.Rectangle.Empty;
        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsNaN(r.X) || double.IsNaN(r.Y) ||
                double.IsInfinity(r.X) || double.IsInfinity(r.Y))
                return false;
            var x = (int)Math.Round(r.X);
            var y = (int)Math.Round(r.Y);
            var right = (int)Math.Round(r.Right);
            var bottom = (int)Math.Round(r.Bottom);
            var w = right - x;
            var h = bottom - y;
            if (w <= 0 || h <= 0) return false;
            rect = new System.Drawing.Rectangle(x, y, w, h);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int TryGetControlTypeId(AutomationElement el)
    {
        try { return el.Current.ControlType.Id; }
        catch { return CtCustom; }
    }

    private static string TryGetName(AutomationElement el)
    {
        try { return (el.Current.Name ?? string.Empty).Trim(); }
        catch { return string.Empty; }
    }

    private static void MergeUiaChain(
        List<UiElementCandidate> chain, List<RawElement> raw,
        System.Drawing.Rectangle windowBounds, System.Drawing.Rectangle virtualBounds)
    {
        var levelMap = new Dictionary<UiElementLevel, UiElementCandidate>();
        UiElementLevel? previous = UiElementLevel.Window;

        foreach (var r in raw)
        {
            var bounds = System.Drawing.Rectangle.Intersect(r.Bounds, virtualBounds);
            if (bounds.Width < 6 || bounds.Height < 6) continue;
            if (bounds.Width >= windowBounds.Width - 2 && bounds.Height >= windowBounds.Height - 2) continue;

            var level = Classify(r.ControlTypeId, bounds, windowBounds, previous);
            if (level == null) continue;

            // 同一层级出现多个容器时，保留更具体（面积更小）的那个
            if (!levelMap.TryGetValue(level.Value, out var existing) ||
                (long)bounds.Width * bounds.Height <= (long)existing.Bounds.Width * existing.Bounds.Height)
            {
                levelMap[level.Value] = new UiElementCandidate
                {
                    Level = level.Value,
                    Bounds = bounds,
                    Name = r.Name
                };
            }
            previous = level.Value;
        }

        foreach (var kv in levelMap.OrderBy(k => (int)k.Key))
        {
            if (chain.Count > 0 && chain[^1].Bounds == kv.Value.Bounds) continue;
            chain.Add(kv.Value);
            if (chain.Count >= 6) break;
        }
    }

    private static UiElementLevel? Classify(
        int typeId, System.Drawing.Rectangle bounds,
        System.Drawing.Rectangle windowBounds, UiElementLevel? previous)
    {
        // 不参与框选的装饰/滚动/标题栏等
        if (typeId == CtScrollBar || typeId == CtTitleBar || typeId == CtStatusBar ||
            typeId == CtSeparator || typeId == CtThumb || typeId == CtToolTip || typeId == CtWindow)
            return null;

        // 卡片类：列表项 / 数据项 / 树节点 / 标签页 / 菜单项
        if (typeId == CtListItem || typeId == CtDataItem || typeId == CtTreeItem ||
            typeId == CtTabItem || typeId == CtMenuItem)
            return UiElementLevel.Card;

        // 图像 / 图表
        if (typeId == CtImage)
            return bounds.Width >= 24 && bounds.Height >= 24 ? UiElementLevel.Chart : UiElementLevel.Control;

        // 常见交互控件
        if (typeId == CtButton || typeId == CtCheckBox || typeId == CtRadioButton ||
            typeId == CtComboBox || typeId == CtEdit || typeId == CtHyperlink ||
            typeId == CtSlider || typeId == CtSpinner || typeId == CtText ||
            typeId == CtProgressBar)
            return UiElementLevel.Control;

        // 容器类：按相对窗口面积与已出现层级归类
        var isContainer = typeId == CtPane || typeId == CtGroup || typeId == CtCustom ||
            typeId == CtDocument || typeId == CtList || typeId == CtTable ||
            typeId == CtDataGrid || typeId == CtTab || typeId == CtMenuBar ||
            typeId == CtToolBar || typeId == CtHeader || typeId == CtHeaderItem ||
            typeId == CtAppBar || typeId == CtTree || typeId == CtMenu;
        if (!isContainer) return UiElementLevel.Control;

        var winArea = Math.Max(1L, (long)windowBounds.Width * windowBounds.Height);
        var ratio = (double)((long)bounds.Width * bounds.Height) / winArea;
        return ClassifyContainerByRatio(ratio, previous);
    }

    private static UiElementLevel ClassifyContainerByRatio(double ratio, UiElementLevel? previous)
    {
        if (previous is null or UiElementLevel.Window)
            return ratio >= 0.18 ? UiElementLevel.MainRegion : UiElementLevel.ContentArea;
        if (previous == UiElementLevel.MainRegion)
            return ratio >= 0.05 ? UiElementLevel.ContentArea : UiElementLevel.Card;
        if (previous == UiElementLevel.ContentArea)
            return ratio >= 0.015 ? UiElementLevel.Card : UiElementLevel.Control;
        if (previous == UiElementLevel.Card)
            return UiElementLevel.Chart;
        return UiElementLevel.Control;
    }

    // ==================== Win32 子窗口回退 ====================

    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int maxCount);

    private static void CollectWin32Chain(
        IntPtr hwnd, int screenX, int screenY, List<UiElementCandidate> chain,
        System.Drawing.Rectangle windowBounds, System.Drawing.Rectangle virtualBounds,
        CancellationToken ct, long deadlineTicks)
    {
        var rects = new List<(System.Drawing.Rectangle Rect, string Name)>();
        try
        {
            EnumChildWindows(hwnd, (child, _) =>
            {
                if (ct.IsCancellationRequested || Environment.TickCount64 > deadlineTicks) return false;
                try
                {
                    if (!IsWindowVisible(child)) return true;
                    if (!GetWindowRect(child, out var wr)) return true;
                    var r = System.Drawing.Rectangle.Intersect(
                        System.Drawing.Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom),
                        virtualBounds);
                    if (r.Width < 8 || r.Height < 8) return true;
                    if (screenX < r.Left || screenX >= r.Right || screenY < r.Top || screenY >= r.Bottom)
                        return true;
                    if (r.Width >= windowBounds.Width - 2 && r.Height >= windowBounds.Height - 2)
                        return true;
                    var sb = new StringBuilder(128);
                    var nm = GetWindowText(child, sb, sb.Capacity) > 0 ? sb.ToString().Trim() : string.Empty;
                    rects.Add((r, nm));
                }
                catch
                {
                    // 忽略单个子窗口错误
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 忽略枚举失败
        }
        if (rects.Count == 0) return;

        // 面积大的在前（外层容器 → 内层），去重后逐级归类
        var ordered = rects
            .GroupBy(x => x.Rect)
            .Select(g => g.First())
            .OrderByDescending(x => (long)x.Rect.Width * x.Rect.Height)
            .ToList();

        UiElementLevel? previous = UiElementLevel.Window;
        var winArea = Math.Max(1L, (long)windowBounds.Width * windowBounds.Height);
        var usedLevels = new HashSet<UiElementLevel>();
        foreach (var item in ordered)
        {
            var ratio = (double)((long)item.Rect.Width * item.Rect.Height) / winArea;
            var level = ClassifyContainerByRatio(ratio, previous);
            if (!usedLevels.Add(level)) continue;
            if (chain.Count > 0 && chain[^1].Bounds == item.Rect) continue;

            chain.Add(new UiElementCandidate
            {
                Level = level,
                Bounds = item.Rect,
                Name = item.Name
            });
            previous = level;
            if (chain.Count >= 6) break;
        }
    }
}
