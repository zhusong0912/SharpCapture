using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SharpCapture.Services;

/// <summary>
/// 滚动长截图过程中的进度。
/// Thumbnail 为当前已拼接内容的等比缩略图（可能为 null），所有权移交接收方，用完需 Dispose。
/// </summary>
public sealed record ScrollCaptureProgress(int Frames, int TotalHeight, string Message, Bitmap? Thumbnail = null);

/// <summary>滚动长截图结果（Image 所有权归调用方，用完需 Dispose）</summary>
public sealed class ScrollCaptureResult
{
    public required Bitmap Image { get; init; }
    public int Frames { get; init; }
    public bool ReachedEnd { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 滚动长截图的结束控制：采集在后台线程轮询，UI 线程（如全局鼠标钩子）调用 RequestFinish 结束采集并保留已拼接内容。
/// </summary>
public sealed class ScrollCaptureControl
{
    private volatile bool _finishRequested;

    public bool FinishRequested => _finishRequested;

    public void RequestFinish() => _finishRequested = true;
}

/// <summary>
/// 滚动长截图（手动滚动模式）：固定选区，不再自动发送滚轮，由用户自己用鼠标滚轮滚动目标窗口；
/// 服务在后台持续采样选区画面，一旦检测到画面变化就尝试与上一帧做「灰度行对齐」求滚动位移与新行，
/// 把新滚动出来的行追加到结果；用户点击鼠标左键（由 GlobalMouseHook 通知）即可结束并返回已拼接的长图，
/// 按 Esc 则取消放弃。因此可以从任意位置开始、滚到任意位置结束，只截中间一段。
/// 真实窗口（资源管理器、浏览器等）选区里往往包含固定不动的页眉/页脚（标题栏、工具栏、列头、状态栏）
/// 和固定侧栏（资源管理器导航栏等），且滚动重采样有亚像素抗锯齿差异、鼠标悬停高亮会变化，因此：
/// 1) 先剔除两帧顶部/底部同位置不变的行（页眉/页脚）；
/// 2) 对页眉以下的滚动内容做行级灰度对齐（粗扫 + 精确复核），取平均误差最小的位移，
///    并用中位数误差作为「完全不匹配」的基线做置信度校验；
/// 3) 按列区分「滚动内容列」与「固定列」（侧栏、滚动条、空白背景）：追加新行时固定列用该列主色填充，
///    避免把固定侧栏的底部内容反复贴进长图。
/// 某帧无法对齐（滚动过快/向上滚/动画中）时只丢弃该帧、保持基准帧不变，等用户慢速继续滚；
/// 不会自动结束采集。
/// </summary>
public static class ScrollCaptureService
{
    /// <summary>选区高度低于此值时相邻两帧可能完全没有重叠，无法可靠拼接</summary>
    public const int MinSelectionHeight = 100;

    public const int MaxTotalHeight = 30000;
    public const int MaxFrames = 300;

    private const int PollIntervalMs = 30;       // 等待用户滚动时的抓帧间隔
    private const int MissStreakHint = 3;        // 连续多少次画面变化匹配失败后提示用户慢点滚
    private const int MinOverlapRows = 24;       // 内容重叠区不足这么多行认为匹配不可靠
    private const int TailVerifyRows = 32;       // 重叠区底部（紧贴新行上方）必须基本一致的校验行数
    private const int HeaderRowTol = 4;          // 同位置两行平均灰度差 ≤ 此值视为“固定不变的行”
    private const int MatchRowTol = 10;          // 对齐后两行平均灰度差 ≤ 此值视为“同一行”（容忍亚像素/悬停高亮）
    private const double MinMatchedRatio = 0.75; // 内容重叠区对齐命中率下限
    private const double TailMatchedRatio = 0.75;// 重叠区底部校验命中率下限
    private const double ConfidenceRatio = 0.85; // 最优位移误差须 ≤ 中位数误差 × 此值
    private const double ConfidenceMargin = 1.2; // 且至少比中位数低这么多灰度级，防止假匹配
    private const double HardMaxMean = 12.0;     // 最优位移的平均行误差上限（超过视为匹配失败）
    private const int CoarseRowStep = 2;         // 粗扫行步长
    private const int CoarseColStep = 2;         // 粗扫列步长
    private const int CoarseTopCandidates = 5;   // 粗扫后进入精确复核的候选数
    private const int StableIntervalMs = 70;     // 画面稳定判定的两次抓帧间隔
    private const int StableMaxTries = 16;       // 等待画面稳定最多抓帧次数（约 1.1 秒）

    /// <summary>
    /// 在后台线程执行手动滚动长截图：等待用户用滚轮滚动选区内的目标窗口，
    /// 持续采样并拼接新出现的行；control.RequestFinish() 后结束并返回当前已拼接结果。
    /// 注意：调用前调用方应先隐藏自己的遮罩窗口，否则截到的是遮罩。
    /// </summary>
    /// <param name="region">选区物理像素矩形（整屏坐标，可含多屏负坐标）</param>
    /// <param name="targetWindow">目标顶层窗口句柄（开始时激活一次）；0 表示不强制前台</param>
    /// <param name="ct">取消令牌（Esc 取消，丢弃本次长截图）</param>
    /// <param name="control">结束控制（左键结束，保留已拼接内容并生成结果）</param>
    public static Task<ScrollCaptureResult> CaptureAsync(
        Rectangle region,
        IntPtr targetWindow,
        CancellationToken ct,
        ScrollCaptureControl? control = null,
        IProgress<ScrollCaptureProgress>? progress = null)
        => Task.Run(() => CaptureCore(region, targetWindow, control, progress, ct), ct);

    private static ScrollCaptureResult CaptureCore(
        Rectangle region,
        IntPtr targetWindow,
        ScrollCaptureControl? control,
        IProgress<ScrollCaptureProgress>? progress,
        CancellationToken ct)
    {
        if (region.Width < 40 || region.Height < MinSelectionHeight)
            throw new InvalidOperationException(
                $"选区太小（{region.Width}×{region.Height}），滚动长截图建议选区高度至少 {MinSelectionHeight} 像素。");

        Frame prev = default;
        var rows = new List<byte[]>();
        var frames = 0;
        var reachedEnd = false;
        var message = "已完成";
        var missStreak = 0;
        long lastThumbTick = 0;

        // 统一上报进度：平时按 ~250ms 节流生成缩略图（避免每 30ms 都重建位图），关键节点强制生成。
        // 返回的缩略图所有权随进度移交接收方，接收方负责 Dispose。
        void ReportProgress(int frameCount, string text, bool force = false)
        {
            if (progress == null) return;
            Bitmap? thumb = null;
            var now = Environment.TickCount64;
            if (force || now - lastThumbTick >= 250)
            {
                thumb = BuildThumbnail(rows, region.Width);
                lastThumbTick = now;
            }
            progress.Report(new ScrollCaptureProgress(frameCount, rows.Count, text, thumb));
        }

        try
        {
            // 1) 激活目标窗口，让用户直接滚轮就能滚动它（光标不动，用户自己把鼠标放在窗口上滚）
            if (targetWindow != IntPtr.Zero)
                Win32Api.ForceForegroundWindow(targetWindow);
            Thread.Sleep(320); // 等遮罩隐藏、窗口激活重绘完成
            ct.ThrowIfCancellationRequested();

            // 2) 第一帧作为基准（原始行数据保存在内存列表里，拼接时不再反复拷贝整张长图）
            prev = CaptureStable(region, ct);
            rows = ReadAllRows(prev.Bmp);
            frames = 1;
            ReportProgress(frames, "第 1 帧 · 请用滚轮滚动窗口，点击左键结束", force: true);

            // 3) 等待用户手动滚动：轮询抓帧，画面变化即尝试与基准帧对齐并追加新行
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (control?.FinishRequested == true)
                {
                    message = frames <= 1 ? "已结束截取（仅当前选区）" : "已结束截取（点击鼠标左键）";
                    break;
                }
                if (frames >= MaxFrames)
                {
                    reachedEnd = true;
                    message = $"已达到最大帧数 {MaxFrames}，已停止";
                    break;
                }
                if (rows.Count >= MaxTotalHeight)
                {
                    reachedEnd = true;
                    message = $"已达到最大高度 {MaxTotalHeight} px，已停止";
                    break;
                }

                Thread.Sleep(PollIntervalMs);
                if (control?.FinishRequested == true) continue; // 回到循环头统一收尾

                var frame = Grab(region);
                if (FramesEqual(prev, frame))
                {
                    // 画面没变化：继续等用户滚动（或点击结束）
                    frame.Bmp.Dispose();
                    continue;
                }

                var match = FindScrollShift(prev, frame);
                if (match is not { } m)
                {
                    // 滚动过快 / 向上滚 / 画面动画中：丢弃这一帧，基准帧保持不变，
                    // 等用户慢速滚到能与基准重叠的位置，或直接点击左键结束保留已拼好的部分。
                    frame.Bmp.Dispose();
                    if (++missStreak == MissStreakHint)
                        ReportProgress(frames, "未能匹配新画面：请慢速向下滚动，或点击左键结束");
                    continue;
                }
                missStreak = 0;

                // 首帧整帧放进结果时，页脚（如状态栏）也被带进来了；页脚不随滚动变化，
                // 拼接前先把它从结果底部裁掉，避免它卡在长图中间。
                if (frames == 1 && m.FooterRows > 0 && rows.Count > m.FooterRows * 2)
                    rows.RemoveRange(rows.Count - m.FooterRows, m.FooterRows);

                // 只追加 frame 中滚动出来的新行：位于 [h - 页脚 - 滚动位移, h - 页脚)
                var newRows = m.Shift;
                var appendFromY = frame.Bmp.Height - m.FooterRows - newRows;
                var allowed = Math.Min(newRows, MaxTotalHeight - rows.Count);

                // 固定列（侧栏/滚动条/空白背景）与滚动列分开处理
                var (dynamicCols, fallback) = AnalyzeColumns(prev, frame, m.HeaderRows, m.FooterRows, m.Shift, region.Width);
                AppendRowsFromBitmap(rows, frame.Bmp, appendFromY, allowed, region.Width, dynamicCols, fallback);

                frames++;
                prev.Bmp.Dispose();
                prev = frame;
                ReportProgress(frames, $"第 {frames} 帧 · 已拼接 {rows.Count} px · 左键结束");
            }

            var image = BuildBitmap(rows, region.Width);
            ReportProgress(frames, message, force: true);
            return new ScrollCaptureResult
            {
                Image = image,
                Frames = frames,
                ReachedEnd = reachedEnd,
                Message = message
            };
        }
        finally
        {
            if (prev.Bmp != null) prev.Bmp.Dispose();
        }
    }

    /// <summary>抓一帧，并反复抓到连续两帧逐像素一致（滚动动画完全停稳）为止</summary>
    private static Frame CaptureStable(Rectangle region, CancellationToken ct)
    {
        var current = Grab(region);
        for (var i = 0; i < StableMaxTries; i++)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(StableIntervalMs);
            var next = Grab(region);
            if (FramesEqual(current, next))
            {
                next.Bmp.Dispose();
                return current;
            }
            current.Bmp.Dispose();
            current = next;
        }
        return current;
    }

    private static Frame Grab(Rectangle region)
    {
        var bmp = ScreenCaptureService.CaptureRegion(region.X, region.Y, region.Width, region.Height);
        var (gray, usable) = GrayRows(bmp);
        return new Frame(bmp, gray, usable);
    }

    /// <summary>带灰度数组的一帧画面（Gray 每行 usable 字节，跳过右侧滚动条区域）</summary>
    private readonly record struct Frame(Bitmap Bmp, byte[] Gray, int Usable);

    /// <summary>两帧是否逐像素一致（按灰度数组比较，用于判定画面停稳 / 未滚动）</summary>
    private static bool FramesEqual(Frame a, Frame b)
        => a.Usable == b.Usable && a.Gray.AsSpan().SequenceEqual(b.Gray);

    /// <summary>提取每行灰度（跳过右侧滚动条区域，避免滚动条滑块移动干扰）</summary>
    private static (byte[] Gray, int Usable) GrayRows(Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var skipRight = w >= 80 ? Math.Clamp(w / 25, 16, 48) : 0;
        var usable = Math.Max(1, w - skipRight);
        var gray = new byte[h * usable];

        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[w * 4];
            for (var y = 0; y < h; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                var baseIdx = y * usable;
                for (var x = 0; x < usable; x++)
                {
                    var o = x * 4;
                    gray[baseIdx + x] = (byte)((row[o] * 29 + row[o + 1] * 150 + row[o + 2] * 77) >> 8);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return (gray, usable);
    }

    /// <summary>两行灰度绝对差总和</summary>
    private static int RowSad(byte[] a, int rowA, byte[] b, int rowB, int u)
    {
        var ia = rowA * u;
        var ib = rowB * u;
        var sum = 0;
        for (var x = 0; x < u; x++)
            sum += Math.Abs(a[ia + x] - b[ib + x]);
        return sum;
    }

    /// <summary>两帧对齐结果</summary>
    private readonly record struct ScrollShift(int Shift, int HeaderRows, int FooterRows, int ContentOverlap, int MatchedRows);

    /// <summary>
    /// 在两帧之间找滚动位移（向下滚动 shift 像素）。
    /// </summary>
    private static ScrollShift? FindScrollShift(Frame prev, Frame next)
    {
        var h = prev.Bmp.Height;
        var u = prev.Usable;
        if (next.Bmp.Height != h || next.Usable != u || u < 8 || h < MinOverlapRows * 2) return null;

        var pa = prev.Gray;
        var pb = next.Gray;

        // 1) 固定页眉：两帧顶部同位置逐行一致的行（标题栏/工具栏/列头等，滚动时不动）
        var headerTolSum = HeaderRowTol * u;
        var header = 0;
        while (header < h && RowSad(pa, header, pb, header, u) <= headerTolSum) header++;
        if (header >= h) return null; // 整帧相同（调用方已用 FramesEqual 过滤）

        // 2) 粗扫全部候选位移（行/列各隔 1 采样），求页眉以下内容的平均行误差
        var maxShift = h - header - MinOverlapRows;
        if (maxShift < 1) return null;
        var coarse = new double[maxShift + 1];
        for (var d = 1; d <= maxShift; d++)
        {
            long sum = 0;
            long n = 0;
            for (var y = header; y < h - d; y += CoarseRowStep)
            {
                var ia = (y + d) * u;
                var ib = y * u;
                for (var x = 0; x < u; x += CoarseColStep)
                {
                    sum += Math.Abs(pa[ia + x] - pb[ib + x]);
                    n++;
                }
            }
            coarse[d] = sum / (double)n;
        }

        // 中位数误差作为「完全不匹配」基线
        var sorted = new double[maxShift];
        Array.Copy(coarse, 1, sorted, 0, maxShift);
        Array.Sort(sorted);
        var median = sorted[maxShift / 2];

        // 3) 粗扫前几名 + 邻域做全量精确复核，取平均行误差最小的位移
        var candidates = new List<int>(CoarseTopCandidates * 3);
        foreach (var d in Enumerable.Range(1, maxShift).OrderBy(i => coarse[i]).Take(CoarseTopCandidates))
            for (var k = Math.Max(1, d - 1); k <= Math.Min(maxShift, d + 1); k++)
                if (!candidates.Contains(k)) candidates.Add(k);

        var bestShift = -1;
        var bestMean = double.MaxValue;
        foreach (var d in candidates)
        {
            var rows = h - d - header;
            long sum = 0;
            for (var y = header; y < h - d; y++)
                sum += RowSad(pa, y + d, pb, y, u);
            var mean = sum / ((double)rows * u);
            if (mean < bestMean)
            {
                bestMean = mean;
                bestShift = d;
            }
        }
        if (bestShift < 0) return null;

        // 4) 置信度：最优位移误差必须明显低于完全不匹配的基线
        if (bestMean > HardMaxMean) return null;
        if (bestMean > median * ConfidenceRatio) return null;
        if (median - bestMean < ConfidenceMargin) return null;

        // 5) 固定页脚：两帧底部同位置逐行一致的行（状态栏等）
        var footer = 0;
        var footerLimit = h - bestShift - header;
        while (footer < footerLimit && RowSad(pa, h - 1 - footer, pb, h - 1 - footer, u) <= headerTolSum) footer++;

        var overlapEnd = h - footer - bestShift;
        var contentOverlap = overlapEnd - header;
        if (contentOverlap < MinOverlapRows) return null;

        // 6) 重叠区逐行核对：多数行必须是同一行（允许悬停高亮/选中项移动等少量动态行）
        var matched = 0;
        for (var y = header; y < overlapEnd; y++)
            if (RowSad(pa, y + bestShift, pb, y, u) <= MatchRowTol * u) matched++;
        if (matched < contentOverlap * MinMatchedRatio) return null;

        // 7) 重叠区底部（紧贴新行上方）必须基本一致，防止空白/重复内容造成的假位移
        var tail = Math.Min(TailVerifyRows, contentOverlap);
        var tailMatched = 0;
        for (var y = overlapEnd - tail; y < overlapEnd; y++)
            if (RowSad(pa, y + bestShift, pb, y, u) <= MatchRowTol * u) tailMatched++;
        if (tailMatched < tail * TailMatchedRatio) return null;

        return new ScrollShift(bestShift, header, footer, contentOverlap, matched);
    }

    /// <summary>
    /// 分列判定「滚动内容列」与「固定列」，并给固定列求主色（背景色）。
    /// 不能只看“同位置像素是否变化”——重复内容（相同的文件夹图标、相同的日期）同位置也可能完全一样，
    /// 因此同时比较两种对齐方式：
    /// - 同位置对齐（prev[y] vs next[y]）：固定侧栏几乎处处一致，误差≈0；
    /// - 按滚动位移对齐（prev[y+d] vs next[y]）：滚动内容列在这里才一致。
    /// 只有「同位置几乎不变 + 按位移对齐明显变差」的列才判为固定列（侧栏等），
    /// 其余列（含图标/日期等重复内容列、空白列）一律按滚动列原样拷贝像素。
    /// </summary>
    private static (bool[] Dynamic, int[] Fallback) AnalyzeColumns(Frame prev, Frame next, int header, int footer, int shift, int width)
    {
        var h = next.Bmp.Height;
        var u = next.Usable;
        var pa = prev.Gray;
        var pb = next.Gray;
        var dynamicCols = new bool[width];

        var contentStart = Math.Clamp(header, 0, h);
        var overlapEnd = Math.Clamp(h - Math.Max(0, footer) - shift, contentStart, h);
        var rows = overlapEnd - contentStart;

        for (var x = 0; x < Math.Min(u, width); x++)
        {
            if (rows <= 0)
            {
                dynamicCols[x] = true;
                continue;
            }
            long same = 0;
            long shifted = 0;
            for (var y = contentStart; y < overlapEnd; y++)
            {
                same += Math.Abs(pa[y * u + x] - pb[y * u + x]);
                shifted += Math.Abs(pa[(y + shift) * u + x] - pb[y * u + x]);
            }
            var sameMean = same / (double)rows;
            var shiftedMean = shifted / (double)rows;
            var isStatic = sameMean <= 2.0 && shiftedMean >= sameMean + 3.0 && shiftedMean >= 3.0;
            dynamicCols[x] = !isStatic;
        }
        // x >= usable 为右侧滚动条区域，一律按固定列处理

        var fallback = new int[width];
        var rowBytes = width * 4;
        var contentEnd = Math.Max(contentStart, h - Math.Max(0, footer));
        var data = next.Bmp.LockBits(new Rectangle(0, 0, width, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var step = Math.Max(1, Math.Max(1, contentEnd - contentStart) / 24);
            var samples = new List<byte[]>();
            for (var y = contentStart; y < contentEnd; y += step)
            {
                var r = new byte[rowBytes];
                Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), r, 0, rowBytes);
                samples.Add(r);
            }

            var counts = new Dictionary<int, (int Count, int Color)>();
            for (var x = 0; x < width; x++)
            {
                if (dynamicCols[x]) continue;
                counts.Clear();
                var o = x * 4;
                foreach (var r in samples)
                {
                    int b = r[o], g = r[o + 1], red = r[o + 2];
                    var key = ((b >> 4) << 8) | ((g >> 4) << 4) | (red >> 4);
                    var color = unchecked((int)(0xFF000000 | (uint)(b | (g << 8) | (red << 16))));
                    if (counts.TryGetValue(key, out var cur)) counts[key] = (cur.Count + 1, cur.Color);
                    else counts[key] = (1, color);
                }
                var bestColor = unchecked((int)0xFFFFFFFF);
                var bestCount = -1;
                foreach (var kv in counts)
                {
                    if (kv.Value.Count > bestCount)
                    {
                        bestCount = kv.Value.Count;
                        bestColor = kv.Value.Color;
                    }
                }
                fallback[x] = bestColor;
            }
        }
        finally
        {
            next.Bmp.UnlockBits(data);
        }
        return (dynamicCols, fallback);
    }

    /// <summary>读取整张位图的每一行原始像素（32bppArgb）</summary>
    private static List<byte[]> ReadAllRows(Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var rowBytes = w * 4;
        var rows = new List<byte[]>(h);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = new byte[rowBytes];
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowBytes);
                rows.Add(row);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return rows;
    }

    /// <summary>
    /// 把 bmp 的 [srcY, srcY+count) 行追加到 rows。
    /// 滚动内容列直接拷贝像素；固定列用主色填充。
    /// </summary>
    private static void AppendRowsFromBitmap(
        List<byte[]> rows,
        Bitmap bmp,
        int srcY,
        int count,
        int width,
        bool[] dynamicCols,
        int[] fallback)
    {
        if (count <= 0) return;
        var h = bmp.Height;
        var rowBytes = width * 4;
        var data = bmp.LockBits(new Rectangle(0, 0, width, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var r = 0; r < count; r++)
            {
                var sy = srcY + r;
                if (sy < 0 || sy >= h) break;
                var row = new byte[rowBytes];
                Marshal.Copy(IntPtr.Add(data.Scan0, sy * data.Stride), row, 0, rowBytes);
                for (var x = 0; x < width; x++)
                {
                    if (dynamicCols[x]) continue;
                    var o = x * 4;
                    var color = fallback[x];
                    row[o] = (byte)(color & 0xFF);
                    row[o + 1] = (byte)((color >> 8) & 0xFF);
                    row[o + 2] = (byte)((color >> 16) & 0xFF);
                    row[o + 3] = 0xFF;
                }
                rows.Add(row);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>
    /// 从逐行像素抽样生成一张等比缩略图（供滚动过程中实时预览）。
    /// 目标最大宽度约 200px、最大高度约 320px，按行/列等距抽样，避免每帧重建整张长图。
    /// </summary>
    private static Bitmap BuildThumbnail(List<byte[]> rows, int srcWidth)
    {
        const int MaxW = 200;
        const int MaxH = 320;
        var scale = Math.Min(MaxW / (double)Math.Max(1, srcWidth), MaxH / (double)Math.Max(1, rows.Count));
        scale = Math.Min(1.0, scale); // 小图不放大
        var w = Math.Max(1, (int)(srcWidth * scale));
        var h = Math.Max(1, (int)(rows.Count * scale));

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var rowBytes = srcWidth * 4;
            for (var y = 0; y < h; y++)
            {
                var sy = rows.Count <= 1 ? 0 : Math.Min(rows.Count - 1, y * rows.Count / h);
                var srcRow = rows[sy];
                var dest = IntPtr.Add(data.Scan0, y * stride);
                var line = new byte[w * 4];
                for (var x = 0; x < w; x++)
                {
                    var sx = Math.Min(srcWidth - 1, x * srcWidth / w) * 4;
                    line[x * 4] = srcRow[sx];
                    line[x * 4 + 1] = srcRow[sx + 1];
                    line[x * 4 + 2] = srcRow[sx + 2];
                    line[x * 4 + 3] = 0xFF;
                }
                Marshal.Copy(line, 0, dest, line.Length);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    /// <summary>把逐行像素组装成最终位图</summary>
    private static Bitmap BuildBitmap(List<byte[]> rows, int width)
    {
        var h = Math.Max(1, rows.Count);
        var bmp = new Bitmap(width, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = width * 4;
            for (var y = 0; y < rows.Count; y++)
                Marshal.Copy(rows[y], 0, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }
}
