using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SharpCapture.Services;

/// <summary>标注工具类型</summary>
public enum AnnotationTool
{
    None, Select,
    Rect, RoundRect, Ellipse, Triangle, Diamond, Pentagon, Hexagon, Star, BlockArrow,
    CalloutRect, CalloutEllipse,
    Line, Arrow, Freehand, Text, Number, Mosaic, Highlight, Blur
}

/// <summary>
/// 一条标注记录。坐标单位：物理像素（与裁剪图 Bitmap 坐标一致）。
/// </summary>
public sealed class AnnotationAction
{
    public AnnotationTool Tool { get; set; }
    public System.Drawing.Color Color { get; set; } = System.Drawing.Color.Red;
    public int Thickness { get; set; } = 3;
    public int X1 { get; set; }
    public int Y1 { get; set; }
    public int X2 { get; set; }
    public int Y2 { get; set; }
    public List<System.Drawing.Point> Points { get; set; } = new();
    public string Text { get; set; } = string.Empty;
    public int Number { get; set; }
    /// <summary>文字标注专用字号（物理像素）；0 表示沿用旧规则按 Thickness 推算</summary>
    public int TextFontSize { get; set; }
    /// <summary>气泡尾巴尖端坐标（物理像素）；小于 0 表示没有尾巴</summary>
    public int TailX { get; set; } = -1;
    /// <summary>气泡尾巴尖端坐标（物理像素）；小于 0 表示没有尾巴</summary>
    public int TailY { get; set; } = -1;
}

/// <summary>
/// 标注渲染引擎：纯函数式，输入底图 + 标注列表 → 输出合成图。
/// 每次渲染从原图 clone 重放所有 action，撤销只需移除最后一个 action，省内存且实现简洁。
/// 马赛克直接操作像素；序号/文字/箭头基于 GDI+。
/// </summary>
public static class AnnotationRenderer
{
    public const string TextFontFamily = "Microsoft YaHei";

    /// <summary>文字标注的有效物理像素字号（独立字号优先，兼容未保存字号的旧标注）</summary>
    public static int GetTextFontSize(AnnotationAction a)
        => a.TextFontSize > 0 ? a.TextFontSize : 9 + a.Thickness * 3;

    /// <summary>文字行高（像素），与 WPF TextBox 默认行高保持一致</summary>
    public static float GetTextLineHeight(int fontSizePx) => fontSizePx * 1.35f;

    // ==================== 图形（形状）工具 ====================

    /// <summary>是否是「图形」类工具：矩形、圆角矩形、椭圆、多边形、箭头块、气泡</summary>
    public static bool IsShapeTool(AnnotationTool tool) => tool is
        AnnotationTool.Rect or AnnotationTool.RoundRect or AnnotationTool.Ellipse or
        AnnotationTool.Triangle or AnnotationTool.Diamond or AnnotationTool.Pentagon or
        AnnotationTool.Hexagon or AnnotationTool.Star or AnnotationTool.BlockArrow or
        AnnotationTool.CalloutRect or AnnotationTool.CalloutEllipse;

    /// <summary>是否是带尾巴的气泡工具</summary>
    public static bool IsCalloutTool(AnnotationTool tool) => tool is
        AnnotationTool.CalloutRect or AnnotationTool.CalloutEllipse;

    /// <summary>各类图形的归一化顶点（0~1 相对包围盒），多边形图形按此缩放绘制</summary>
    private static PointF[] GetUnitPoints(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Triangle => new[] { new PointF(0.5f, 0f), new PointF(1f, 1f), new PointF(0f, 1f) },
        AnnotationTool.Diamond => new[] { new PointF(0.5f, 0f), new PointF(1f, 0.5f), new PointF(0.5f, 1f), new PointF(0f, 0.5f) },
        AnnotationTool.Pentagon => new[]
        {
            new PointF(0.5f, 0f), new PointF(1f, 0.382f), new PointF(0.809f, 1f),
            new PointF(0.191f, 1f), new PointF(0f, 0.382f)
        },
        AnnotationTool.Hexagon => new[]
        {
            new PointF(0.25f, 0f), new PointF(0.75f, 0f), new PointF(1f, 0.5f),
            new PointF(0.75f, 1f), new PointF(0.25f, 1f), new PointF(0f, 0.5f)
        },
        AnnotationTool.Star => new[]
        {
            new PointF(0.5f, 0f), new PointF(0.6176f, 0.3382f), new PointF(0.9755f, 0.3455f),
            new PointF(0.6902f, 0.5618f), new PointF(0.7939f, 0.9045f), new PointF(0.5f, 0.7f),
            new PointF(0.2061f, 0.9045f), new PointF(0.3098f, 0.5618f), new PointF(0.0245f, 0.3455f),
            new PointF(0.3824f, 0.3382f)
        },
        AnnotationTool.BlockArrow => new[]
        {
            new PointF(0f, 0.28f), new PointF(0.6f, 0.28f), new PointF(0.6f, 0f), new PointF(1f, 0.5f),
            new PointF(0.6f, 1f), new PointF(0.6f, 0.72f), new PointF(0f, 0.72f)
        },
        _ => Array.Empty<PointF>()
    };

    /// <summary>多边形图形的实际顶点（物理像素）；非多边形图形返回空数组</summary>
    public static PointF[] GetPolygonPoints(AnnotationTool tool, RectangleF rect)
    {
        var unit = GetUnitPoints(tool);
        if (unit.Length == 0) return Array.Empty<PointF>();
        var pts = new PointF[unit.Length];
        for (var i = 0; i < unit.Length; i++)
            pts[i] = new PointF(rect.Left + unit[i].X * rect.Width, rect.Top + unit[i].Y * rect.Height);
        return pts;
    }

    /// <summary>圆角矩形路径</summary>
    private static GraphicsPath RoundedRectPath(Rectangle r, float radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return path;
        radius = Math.Clamp(radius, 0, Math.Min(r.Width, r.Height) / 2f);
        var d = radius * 2f;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>椭圆上的点（角度制，0 在正右方）</summary>
    private static PointF EllipsePoint(float cx, float cy, float rx, float ry, double angle)
        => new((float)(cx + rx * Math.Cos(angle)), (float)(cy + ry * Math.Sin(angle)));

    /// <summary>矩形周长参数 → 坐标（s 从左上角沿顺时针递增）</summary>
    private static PointF RectPerimeterPoint(RectangleF r, double s)
    {
        double w = r.Width, h = r.Height, perim = 2 * (w + h);
        s = ((s % perim) + perim) % perim;
        if (s < w) return new PointF((float)(r.Left + s), r.Top);
        s -= w;
        if (s < h) return new PointF(r.Right, (float)(r.Top + s));
        s -= h;
        if (s < w) return new PointF((float)(r.Right - s), r.Bottom);
        s -= w;
        return new PointF(r.Left, (float)(r.Bottom - s));
    }

    /// <summary>从矩形中心指向尾巴尖端的射线与边框的交点，以及对应的周长参数</summary>
    private static (PointF point, double s) RectAttachPoint(RectangleF r, PointF tip)
    {
        var cx = r.Left + r.Width / 2f;
        var cy = r.Top + r.Height / 2f;
        var dx = tip.X - cx;
        var dy = tip.Y - cy;
        var bestT = float.MaxValue;
        var best = new PointF(cx, cy);
        var edge = -1;

        if (Math.Abs(dx) > 0.001f)
        {
            var t = (r.Left - cx) / dx;
            if (t > 0 && t < bestT)
            {
                var y = cy + dy * t;
                if (y >= r.Top - 0.5f && y <= r.Bottom + 0.5f) { bestT = t; best = new PointF(r.Left, y); edge = 3; }
            }
            t = (r.Right - cx) / dx;
            if (t > 0 && t < bestT)
            {
                var y = cy + dy * t;
                if (y >= r.Top - 0.5f && y <= r.Bottom + 0.5f) { bestT = t; best = new PointF(r.Right, y); edge = 1; }
            }
        }
        if (Math.Abs(dy) > 0.001f)
        {
            var t = (r.Top - cy) / dy;
            if (t > 0 && t < bestT)
            {
                var x = cx + dx * t;
                if (x >= r.Left - 0.5f && x <= r.Right + 0.5f) { bestT = t; best = new PointF(x, r.Top); edge = 0; }
            }
            t = (r.Bottom - cy) / dy;
            if (t > 0 && t < bestT)
            {
                var x = cx + dx * t;
                if (x >= r.Left - 0.5f && x <= r.Right + 0.5f) { bestT = t; best = new PointF(x, r.Bottom); edge = 2; }
            }
        }

        double s = edge switch
        {
            0 => best.X - r.Left,
            1 => r.Width + (best.Y - r.Top),
            2 => r.Width + r.Height + (r.Right - best.X),
            3 => 2 * r.Width + r.Height + (r.Bottom - best.Y),
            _ => 0
        };
        return (best, s);
    }

    /// <summary>带尾巴的矩形气泡路径（尾巴口在边框上开一个缺口）</summary>
    private static GraphicsPath CalloutRectPath(RectangleF r, PointF tip, float baseHalf)
    {
        var path = new GraphicsPath();
        if (r.Width < 2 || r.Height < 2) return path;
        var (_, sAttach) = RectAttachPoint(r, tip);
        var perim = 2 * (r.Width + r.Height);
        var sA = (sAttach - baseHalf + perim * 2) % perim;
        var sB = (sAttach + baseHalf) % perim;
        // 从 A 逆着周长方向绕到 B：正好跳过尾巴口那一小段
        var span = (sA - sB + perim) % perim;
        var steps = Math.Max(8, (int)(span / 4));
        var pts = new List<PointF>((int)steps + 2);
        for (var i = 0; i <= steps; i++)
            pts.Add(RectPerimeterPoint(r, sA - span * i / steps));
        pts.Add(tip);
        path.AddPolygon(pts.ToArray());
        return path;
    }

    /// <summary>带尾巴的椭圆气泡路径</summary>
    private static GraphicsPath CalloutEllipsePath(RectangleF r, PointF tip, float baseHalf)
    {
        var path = new GraphicsPath();
        var cx = r.Left + r.Width / 2f;
        var cy = r.Top + r.Height / 2f;
        var rx = r.Width / 2f;
        var ry = r.Height / 2f;
        if (rx < 1 || ry < 1) return path;
        var theta = Math.Atan2(tip.Y - cy, tip.X - cx);
        var rEff = Math.Max(1f, (rx + ry) / 2f);
        var delta = Math.Min(0.8, baseHalf / rEff);
        var start = theta + delta;
        var end = theta - delta - 2 * Math.PI; // 反向绕远路，跳过尾巴口
        var steps = Math.Max(24, (int)(Math.Abs(end - start) / 0.08));
        var pts = new List<PointF>(steps + 2);
        for (var i = 0; i <= steps; i++)
        {
            var t = start + (end - start) * i / steps;
            pts.Add(EllipsePoint(cx, cy, rx, ry, t));
        }
        pts.Add(tip);
        path.AddPolygon(pts.ToArray());
        return path;
    }

    /// <summary>绘制图形类标注</summary>
    private static void DrawShape(Graphics g, AnnotationAction a)
    {
        var rect = NormRect(a);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var pen = new Pen(a.Color, a.Thickness) { LineJoin = LineJoin.Round };
        var baseHalf = Math.Max(8f, 6f + a.Thickness * 2f);

        switch (a.Tool)
        {
            case AnnotationTool.Rect:
                g.DrawRectangle(pen, rect);
                break;
            case AnnotationTool.RoundRect:
                using (var path = RoundedRectPath(rect, Math.Min(rect.Width, rect.Height) * 0.15f))
                    g.DrawPath(pen, path);
                break;
            case AnnotationTool.Ellipse:
                g.DrawEllipse(pen, rect);
                break;
            case AnnotationTool.CalloutRect:
                if (a.TailX >= 0 && a.TailY >= 0)
                    using (var path = CalloutRectPath(rect, new PointF(a.TailX, a.TailY), baseHalf))
                        g.DrawPath(pen, path);
                else
                    using (var path = RoundedRectPath(rect, Math.Min(rect.Width, rect.Height) * 0.12f))
                        g.DrawPath(pen, path);
                break;
            case AnnotationTool.CalloutEllipse:
                if (a.TailX >= 0 && a.TailY >= 0)
                    using (var path = CalloutEllipsePath(rect, new PointF(a.TailX, a.TailY), baseHalf))
                        g.DrawPath(pen, path);
                else
                    g.DrawEllipse(pen, rect);
                break;
            default:
            {
                var pts = GetPolygonPoints(a.Tool, rect);
                if (pts.Length >= 3) g.DrawPolygon(pen, pts); // 多边形必须闭合，用 DrawPolygon 而不是 DrawLines
                else if (pts.Length == 2) g.DrawLines(pen, pts);
                break;
            }
        }
    }

    /// <summary>点是否落在多边形内（射线法）</summary>
    public static bool PointInPolygon(IReadOnlyList<PointF> pts, PointF p)
    {
        if (pts.Count < 3) return false;
        var inside = false;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            if ((pts[i].Y > p.Y) != (pts[j].Y > p.Y) &&
                p.X < (pts[j].X - pts[i].X) * (p.Y - pts[i].Y) / (pts[j].Y - pts[i].Y) + pts[i].X)
                inside = !inside;
        }
        return inside;
    }

    private static StringFormat TextFormat()
        => new(StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Near
        };

    /// <summary>按行数测量文字标注的像素宽高（不依赖屏幕 HDC，纯内存测量）</summary>
    public static System.Drawing.Size MeasureText(string text, int fontSizePx)
    {
        if (string.IsNullOrEmpty(text)) return new System.Drawing.Size(0, 0);
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var font = new Font(TextFontFamily, Math.Max(6, fontSizePx), FontStyle.Bold, GraphicsUnit.Pixel);
        using var sf = TextFormat();
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var maxW = 0f;
        foreach (var line in lines)
        {
            var size = g.MeasureString(line, font, int.MaxValue, sf);
            if (size.Width > maxW) maxW = size.Width;
        }
        var h = lines.Length * GetTextLineHeight(Math.Max(6, fontSizePx));
        return new System.Drawing.Size((int)Math.Ceiling(maxW) + 2, (int)Math.Ceiling(h) + 2);
    }

    /// <summary>刷新文字标注的右下角包围盒（X2/Y2），用于拖动与命中测试</summary>
    public static void UpdateTextBounds(AnnotationAction a)
    {
        var size = MeasureText(a.Text, GetTextFontSize(a));
        a.X2 = a.X1 + Math.Max(1, size.Width);
        a.Y2 = a.Y1 + Math.Max(1, size.Height);
    }

    /// <summary>绘制选中标注的锚点（仅编辑预览，不写进最终图片）</summary>
    public static Bitmap Render(Bitmap baseBitmap, IReadOnlyList<AnnotationAction> actions,
        AnnotationAction? preview = null, AnnotationAction? selected = null)
    {
        var result = (Bitmap)baseBitmap.Clone();
        using (var g = Graphics.FromImage(result))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            foreach (var a in actions)
                DrawOne(g, result, a);
            if (preview != null)
                DrawOne(g, result, preview);
            if (selected != null)
                DrawSelectionHandles(g, selected);
        }
        return result;
    }

    /// <summary>
    /// 选中标注的控制点（仅编辑预览，不进最终图）：
    /// 箭头/直线显示两端锚点；矩形/椭圆/马赛克/模糊显示四角 + 四边中点共 8 个控制点。
    /// </summary>
    private static void DrawSelectionHandles(Graphics g, AnnotationAction a)
    {
        var scale = Math.Clamp(a.Thickness / 3f, 1f, 2f);
        var r = 4.5f * scale;
        using var border = new Pen(Color.FromArgb(255, 0, 140, 255), 2f * scale);
        using var halo = new Pen(Color.FromArgb(160, 0, 180, 255), 1.5f * scale) { DashStyle = DashStyle.Dash };

        IEnumerable<PointF> handles;
        var drawTail = false;
        if (a.Tool is AnnotationTool.Arrow or AnnotationTool.Line)
        {
            g.DrawLine(halo, a.X1, a.Y1, a.X2, a.Y2);
            handles = new[] { new PointF(a.X1, a.Y1), new PointF(a.X2, a.Y2) };
        }
        else if (a.Tool is AnnotationTool.Rect or AnnotationTool.RoundRect or AnnotationTool.Ellipse
            or AnnotationTool.Mosaic or AnnotationTool.Blur)
        {
            var rect = NormRect(a);
            if (a.Tool == AnnotationTool.Ellipse)
                g.DrawEllipse(halo, rect);
            else
                g.DrawRectangle(halo, rect);
            handles = BoxHandles(rect);
        }
        else if (IsShapeTool(a.Tool))
        {
            // 多边形/箭头块/气泡：统一用包围盒控制点，气泡额外画尾巴尖端圆点
            var rect = NormRect(a);
            g.DrawRectangle(halo, rect);
            handles = BoxHandles(rect);
            drawTail = IsCalloutTool(a.Tool) && a.TailX >= 0 && a.TailY >= 0;
        }
        else if (a.Tool is AnnotationTool.Number)
        {
            // 序号是圆形标记：只支持整体拖动，画一圈虚线高亮表示已选中（无缩放控制点）
            var center = new PointF(a.X1, a.Y1);
            var rad = 10 + a.Thickness + 5;
            g.DrawEllipse(halo, center.X - rad, center.Y - rad, rad * 2, rad * 2);
            return;
        }
        else if (a.Tool is AnnotationTool.Text)
        {
            g.DrawRectangle(halo, NormRect(a));
            return;
        }
        else return;

        foreach (var pt in handles)
        {
            g.FillEllipse(Brushes.White, pt.X - r, pt.Y - r, r * 2, r * 2);
            g.DrawEllipse(border, pt.X - r, pt.Y - r, r * 2, r * 2);
        }

        if (drawTail)
        {
            var t = new PointF(a.TailX, a.TailY);
            g.FillEllipse(Brushes.White, t.X - r, t.Y - r, r * 2, r * 2);
            g.DrawEllipse(border, t.X - r, t.Y - r, r * 2, r * 2);
        }
    }

    /// <summary>包围盒的 8 个控制点（四角 + 四边中点）</summary>
    private static PointF[] BoxHandles(Rectangle rect)
    {
        var l = rect.Left;
        var t = rect.Top;
        var rr = rect.Right;
        var b = rect.Bottom;
        var mx = (l + rr) / 2f;
        var my = (t + b) / 2f;
        return new[]
        {
            new PointF(l, t), new PointF(mx, t), new PointF(rr, t),
            new PointF(rr, my), new PointF(rr, b), new PointF(mx, b),
            new PointF(l, b), new PointF(l, my)
        };
    }

    private static void DrawOne(Graphics g, Bitmap canvas, AnnotationAction a)
    {
        switch (a.Tool)
        {
            case AnnotationTool.Rect:
            case AnnotationTool.RoundRect:
            case AnnotationTool.Ellipse:
            case AnnotationTool.Triangle:
            case AnnotationTool.Diamond:
            case AnnotationTool.Pentagon:
            case AnnotationTool.Hexagon:
            case AnnotationTool.Star:
            case AnnotationTool.BlockArrow:
            case AnnotationTool.CalloutRect:
            case AnnotationTool.CalloutEllipse:
                DrawShape(g, a);
                break;
            case AnnotationTool.Line:
                using (var pen = new Pen(a.Color, a.Thickness))
                    g.DrawLine(pen, a.X1, a.Y1, a.X2, a.Y2);
                break;
            case AnnotationTool.Arrow:
                DrawArrow(g, a);
                break;
            case AnnotationTool.Freehand:
                DrawFreehand(g, a);
                break;
            case AnnotationTool.Text:
                DrawText(g, a);
                break;
            case AnnotationTool.Number:
                DrawNumber(g, a);
                break;
            case AnnotationTool.Mosaic:
                DrawMosaic(g, canvas, a);
                break;
            case AnnotationTool.Highlight:
                DrawHighlight(g, a);
                break;
            case AnnotationTool.Blur:
                DrawBlur(g, canvas, a);
                break;
        }
    }

    private static Rectangle NormRect(AnnotationAction a)
    {
        var x = Math.Min(a.X1, a.X2);
        var y = Math.Min(a.Y1, a.Y2);
        return new Rectangle(x, y, Math.Abs(a.X2 - a.X1), Math.Abs(a.Y2 - a.Y1));
    }

    private static void DrawArrow(Graphics g, AnnotationAction a)
    {
        using var pen = new Pen(a.Color, a.Thickness) { LineJoin = LineJoin.Round };
        g.DrawLine(pen, a.X1, a.Y1, a.X2, a.Y2);
        // 箭头头部：从终点向两侧张开两条短线
        var angle = Math.Atan2(a.Y2 - a.Y1, a.X2 - a.X1);
        var headLen = 8 + a.Thickness * 2.5;
        var wing = Math.PI / 7;
        var p1 = new PointF((float)(a.X2 - headLen * Math.Cos(angle - wing)), (float)(a.Y2 - headLen * Math.Sin(angle - wing)));
        var p2 = new PointF((float)(a.X2 - headLen * Math.Cos(angle + wing)), (float)(a.Y2 - headLen * Math.Sin(angle + wing)));
        g.DrawLine(pen, a.X2, a.Y2, p1.X, p1.Y);
        g.DrawLine(pen, a.X2, a.Y2, p2.X, p2.Y);
    }

    private static void DrawFreehand(Graphics g, AnnotationAction a)
    {
        if (a.Points.Count == 0) return;
        using var pen = new Pen(a.Color, a.Thickness)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        if (a.Points.Count == 1)
        {
            g.DrawEllipse(pen, a.Points[0].X - a.Thickness / 2f, a.Points[0].Y - a.Thickness / 2f, a.Thickness, a.Thickness);
            return;
        }
        g.DrawLines(pen, a.Points.ToArray());
    }

    private static void DrawText(Graphics g, AnnotationAction a)
    {
        if (string.IsNullOrEmpty(a.Text)) return;
        var fontSize = GetTextFontSize(a);
        using var font = new Font(TextFontFamily, Math.Max(6, fontSize), FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(a.Color);
        using var sf = TextFormat();
        var lineHeight = GetTextLineHeight(fontSize);
        var lines = a.Text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
            g.DrawString(lines[i], font, brush, a.X1, a.Y1 + i * lineHeight, sf);
    }

    private static void DrawNumber(Graphics g, AnnotationAction a)
    {
        var r = 10 + a.Thickness;
        using var brush = new SolidBrush(a.Color);
        g.FillEllipse(brush, a.X1 - r, a.Y1 - r, r * 2, r * 2);
        using var font = new Font("Microsoft YaHei", r, FontStyle.Bold);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(a.Number.ToString(), font, Brushes.White,
            new RectangleF(a.X1 - r, a.Y1 - r, r * 2, r * 2), sf);
    }

    /// <summary>荧光笔：半透明宽线，可叠加出深浅层次</summary>
    private static void DrawHighlight(Graphics g, AnnotationAction a)
    {
        if (a.Points.Count == 0) return;
        var color = Color.FromArgb(96, a.Color.R, a.Color.G, a.Color.B);
        using var pen = new Pen(color, Math.Max(10f, a.Thickness * 4f))
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        if (a.Points.Count == 1)
        {
            var w = Math.Max(10f, a.Thickness * 4f);
            g.FillEllipse(new SolidBrush(color), a.Points[0].X - w / 2f, a.Points[0].Y - w / 2f, w, w);
            return;
        }
        g.DrawLines(pen, a.Points.ToArray());
    }

    /// <summary>模糊：对选区做可分离盒式模糊（直接操作像素）</summary>
    private static void DrawBlur(Graphics g, Bitmap canvas, AnnotationAction a)
    {
        var rect = NormRect(a);
        rect.Intersect(new Rectangle(0, 0, canvas.Width, canvas.Height));
        if (rect.Width < 4 || rect.Height < 4) return;

        // 先把 GDI+ 已绘制内容刷进位图，避免与 LockBits 冲突
        g.Flush();
        var data = canvas.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var w = rect.Width;
            var h = rect.Height;
            var b = new int[w * h];
            var gch = new int[w * h];
            var r = new int[w * h];
            var alpha = new int[w * h];
            var row = new int[w];

            for (var y = 0; y < h; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, w);
                for (var x = 0; x < w; x++)
                {
                    var v = row[x];
                    var i = y * w + x;
                    b[i] = v & 0xFF;
                    gch[i] = (v >> 8) & 0xFF;
                    r[i] = (v >> 16) & 0xFF;
                    alpha[i] = (v >> 24) & 0xFF;
                }
            }

            var radius = Math.Max(3, a.Thickness * 2 + 2);
            BoxBlurChannel(b, w, h, radius);
            BoxBlurChannel(gch, w, h, radius);
            BoxBlurChannel(r, w, h, radius);

            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var i = y * w + x;
                    row[x] = (alpha[i] << 24) | (r[i] << 16) | (gch[i] << 8) | b[i];
                }
                Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), w);
            }
        }
        finally
        {
            canvas.UnlockBits(data);
        }
    }

    /// <summary>单通道盒式模糊（先横向再纵向滑动窗口，边缘钳制）</summary>
    private static void BoxBlurChannel(int[] ch, int w, int h, int radius)
    {
        var tmp = new int[w * h];
        var win = radius * 2 + 1;

        // 横向
        for (var y = 0; y < h; y++)
        {
            var off = y * w;
            var sum = 0;
            for (var k = -radius; k <= radius; k++) sum += ch[off + Math.Clamp(k, 0, w - 1)];
            for (var x = 0; x < w; x++)
            {
                tmp[off + x] = sum / win;
                sum += ch[off + Math.Min(x + radius + 1, w - 1)] - ch[off + Math.Max(x - radius, 0)];
            }
        }

        // 纵向
        for (var x = 0; x < w; x++)
        {
            var sum = 0;
            for (var k = -radius; k <= radius; k++) sum += tmp[Math.Clamp(k, 0, h - 1) * w + x];
            for (var y = 0; y < h; y++)
            {
                ch[y * w + x] = sum / win;
                sum += tmp[Math.Min(y + radius + 1, h - 1) * w + x] - tmp[Math.Max(y - radius, 0) * w + x];
            }
        }
    }

    private static void DrawMosaic(Graphics g, Bitmap canvas, AnnotationAction a)
    {
        var rect = NormRect(a);
        rect.Intersect(new Rectangle(0, 0, canvas.Width, canvas.Height));
        if (rect.Width <= 0 || rect.Height <= 0) return;
        // 先采样每块中心色，再用同一个 Graphics 填充，避免对同一 Bitmap 多重持锁
        var block = Math.Max(6, a.Thickness * 3);
        for (var y = rect.Top; y < rect.Bottom; y += block)
        {
            for (var x = rect.Left; x < rect.Right; x += block)
            {
                var w = Math.Min(block, rect.Right - x);
                var h = Math.Min(block, rect.Bottom - y);
                var c = canvas.GetPixel(x + w / 2, y + h / 2);
                using var brush = new SolidBrush(c);
                g.FillRectangle(brush, x, y, w, h);
            }
        }
    }
}
