using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SharpCapture.Services;

/// <summary>标注工具类型</summary>
public enum AnnotationTool
{
    None, Select, Rect, Ellipse, Line, Arrow, Freehand, Text, Number, Mosaic, Highlight, Blur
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
}

/// <summary>
/// 标注渲染引擎：纯函数式，输入底图 + 标注列表 → 输出合成图。
/// 每次渲染从原图 clone 重放所有 action，撤销只需移除最后一个 action，省内存且实现简洁。
/// 马赛克直接操作像素；序号/文字/箭头基于 GDI+。
/// </summary>
public static class AnnotationRenderer
{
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
        if (a.Tool is AnnotationTool.Arrow or AnnotationTool.Line)
        {
            g.DrawLine(halo, a.X1, a.Y1, a.X2, a.Y2);
            handles = new[] { new PointF(a.X1, a.Y1), new PointF(a.X2, a.Y2) };
        }
        else if (a.Tool is AnnotationTool.Rect or AnnotationTool.Ellipse or AnnotationTool.Mosaic or AnnotationTool.Blur)
        {
            var rect = NormRect(a);
            if (a.Tool == AnnotationTool.Ellipse)
                g.DrawEllipse(halo, rect);
            else
                g.DrawRectangle(halo, rect);
            var l = rect.Left;
            var t = rect.Top;
            var rr = rect.Right;
            var b = rect.Bottom;
            var mx = (l + rr) / 2f;
            var my = (t + b) / 2f;
            handles = new[]
            {
                new PointF(l, t), new PointF(mx, t), new PointF(rr, t),
                new PointF(rr, my), new PointF(rr, b), new PointF(mx, b),
                new PointF(l, b), new PointF(l, my)
            };
        }
        else return;

        foreach (var pt in handles)
        {
            g.FillEllipse(Brushes.White, pt.X - r, pt.Y - r, r * 2, r * 2);
            g.DrawEllipse(border, pt.X - r, pt.Y - r, r * 2, r * 2);
        }
    }

    private static void DrawOne(Graphics g, Bitmap canvas, AnnotationAction a)
    {
        switch (a.Tool)
        {
            case AnnotationTool.Rect:
                using (var pen = new Pen(a.Color, a.Thickness))
                    g.DrawRectangle(pen, NormRect(a));
                break;
            case AnnotationTool.Ellipse:
                using (var pen = new Pen(a.Color, a.Thickness))
                    g.DrawEllipse(pen, NormRect(a));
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
        var fontSize = 9 + a.Thickness * 3;
        using var font = new Font("Microsoft YaHei", fontSize, FontStyle.Bold);
        using var brush = new SolidBrush(a.Color);
        g.DrawString(a.Text, font, brush, a.X1, a.Y1 - fontSize);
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
