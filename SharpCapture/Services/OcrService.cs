using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using RapidOcrNet;
using SharpCapture.Services.Translation;
using SkiaSharp;

namespace SharpCapture.Services;

/// <summary>
/// OCR 识别服务：封装 RapidOcrNet，把 Bitmap 转成识别文本。
/// 默认 models/v5/ 自带 latin（英文）识别器；中文识别器需额外下载，
/// 存在则用中文，否则回退 latin（此时中文截图会识别不准，由上层提示）。
/// </summary>
/// <summary>单个字符（或词）的识别框；TextIndex 为在所属文本行中的起始字符下标</summary>
public sealed record OcrCharBox(string Text, System.Drawing.Rectangle Bounds, int TextIndex);

/// <summary>带位置信息的识别文本行与字符级文本框（坐标单位：输入位图物理像素）</summary>
public sealed record OcrTextLine(string Text, System.Drawing.Rectangle Bounds, IReadOnlyList<OcrCharBox> Chars);

public sealed class OcrService : IDisposable
{
    /// <summary>调试输出总开关：写 %APPDATA%\SharpCapture\ocr_debug\ 下的日志与画框图</summary>
    private const bool EnableDebugOutput = true;
    private const int MaxDebugImages = 8;
    private const long MaxDebugLogBytes = 1024 * 1024;
    private static readonly SKSamplingOptions DebugSampling = new(SKCubicResampler.Mitchell);

    /// <summary>
    /// 针对截图小字/长英文串（如 URL）调优的识别参数：
    /// - UnClipRatio 从 Default 的 1.6 降到 1.2（关键）：外扩过大会让裁剪行含大量背景白边，
    ///   CRNN 统一缩放到高 48 后文字变矮，细笔画字母（d/b/v/x/t）被 CTC 吞掉导致少字；
    ///   实测 4 个真实掉字样本由 0/4 提升到 4/4。
    /// - ImgResize 从 Default 的 1024 提到 2048，避免较大选区缩放过度导致小字漏检；
    /// - 保留 Default 的 Padding=50 与 DBNet 检测阈值（实测减小 Padding、
    ///   放宽 BoxScoreThresh/BoxThresh 或做 2× 放大都会让窄条小图/长 URL 漏检或碎裂）；
    /// - 关闭 180° 角度分类，截图文字均为正向，避免细长英文条误旋转；
    /// - TextScore 置 0 让所有候选块都返回，由本类按 EffectiveTextScore 过滤，
    ///   这样调试日志能记录“因置信度低被丢掉”的块，便于定位少字根因。
    /// </summary>
    private static readonly RapidOcrOptions OcrOptions = RapidOcrOptions.Default with
    {
        ImgResize = 2048,
        UnClipRatio = 1.2f,
        TextScore = 0f,
        DoAngle = false,
    };

    private const float EffectiveTextScore = 0.3f;

    private RapidOcr? _ocr;
    private bool _initialized;
    private readonly string _language;
    private readonly string _recModel;

    public OcrService(string language = "ch", string recModel = OcrModelDownloadService.ModelKeyMobile)
    {
        _language = language;
        _recModel = recModel;
    }

    /// <summary>是否已加载中文识别模型</summary>
    public bool HasChineseModel { get; private set; }

    /// <summary>当前实际加载的识别模型文件名（Initialize 后有效，供设置页显示）</summary>
    public string? ActiveRecModelFileName { get; private set; }

    /// <summary>按语言、用户选择的模型与磁盘文件推断下一次初始化将使用的识别模型文件名（不加载模型）</summary>
    public static string ResolveRecModelFileName(
        string language, string recModel = OcrModelDownloadService.ModelKeyMobile)
    {
        const string latin = "latin_PP-OCRv5_rec_mobile_infer.onnx";
        if (!language.Equals("ch", StringComparison.OrdinalIgnoreCase))
            return latin;

        var modelsDir = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var chDict = Path.Combine(modelsDir, OcrModelDownloadService.DictFileName);
        var hasDict = File.Exists(chDict);
        var hasV6 = File.Exists(Path.Combine(OcrModelDownloadService.GetV6ModelDirectory(),
                        OcrModelDownloadService.V6RecFileName)) &&
                    File.Exists(Path.Combine(OcrModelDownloadService.GetV6ModelDirectory(),
                        OcrModelDownloadService.V6DictFileName));
        var hasServer = hasDict && File.Exists(Path.Combine(modelsDir, OcrModelDownloadService.ServerRecFileName));
        var hasMobile = hasDict && File.Exists(Path.Combine(modelsDir, OcrModelDownloadService.RecFileName));

        // 优先使用用户显式选择的模型；所选模型尚未下载时按 v6 > server > mobile 回退，
        // 保证不会因为偏好指向缺失文件而退化成只能识别英文的 latin 模型。
        if (recModel.Equals(OcrModelDownloadService.ModelKeyV6, StringComparison.OrdinalIgnoreCase) && hasV6)
            return OcrModelDownloadService.V6RecFileName;
        if (recModel.Equals(OcrModelDownloadService.ModelKeyServer, StringComparison.OrdinalIgnoreCase) && hasServer)
            return OcrModelDownloadService.ServerRecFileName;
        if (recModel.Equals(OcrModelDownloadService.ModelKeyMobile, StringComparison.OrdinalIgnoreCase) && hasMobile)
            return OcrModelDownloadService.RecFileName;

        if (hasV6) return OcrModelDownloadService.V6RecFileName;
        if (hasServer) return OcrModelDownloadService.ServerRecFileName;
        if (hasMobile) return OcrModelDownloadService.RecFileName;
        return latin;
    }

    /// <summary>识别模型文件名 → 界面显示名</summary>
    public static string GetModelDisplayName(string? fileName) => fileName switch
    {
        OcrModelDownloadService.V6RecFileName => "PP-OCRv6 medium（高精度中文，约 76MB）",
        OcrModelDownloadService.ServerRecFileName => "PP-OCRv5 server（旧版高精度中文，约 84MB）",
        OcrModelDownloadService.RecFileName => "PP-OCRv5 mobile（默认小型中文，约 16MB）",
        "latin_PP-OCRv5_rec_mobile_infer.onnx" => "PP-OCRv5 latin（内置英文识别器）",
        _ => "未加载"
    };

    public void Initialize()
    {
        if (_initialized) return;

        _ocr = new RapidOcr();
        var modelsDir = Path.Combine(AppContext.BaseDirectory, "models", "v5");

        var detPath = Path.Combine(modelsDir, "ch_PP-OCRv5_mobile_det.onnx");
        var clsPath = Path.Combine(modelsDir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx");
        var latinRec = Path.Combine(modelsDir, "latin_PP-OCRv5_rec_mobile_infer.onnx");
        var latinDict = Path.Combine(modelsDir, "ppocrv5_latin_dict.txt");

        // 中文识别器由用户在「设置 → 文字识别（OCR）」选择，默认随包自带的 mobile（最小模型）。
        // 识别不准时可手动下载 v6 medium / v5 server，下载完成自动切换并立即生效。
        var v6Dir = OcrModelDownloadService.GetV6ModelDirectory();
        var v6Rec = Path.Combine(v6Dir, OcrModelDownloadService.V6RecFileName);
        var v6Dict = Path.Combine(v6Dir, OcrModelDownloadService.V6DictFileName);
        var chRecServer = Path.Combine(modelsDir, OcrModelDownloadService.ServerRecFileName);
        var chRecMobile = Path.Combine(modelsDir, OcrModelDownloadService.RecFileName);
        var chDict = Path.Combine(modelsDir, OcrModelDownloadService.DictFileName);
        var resolved = ResolveRecModelFileName(_language, _recModel);
        string? chRec = resolved switch
        {
            OcrModelDownloadService.V6RecFileName => v6Rec,
            OcrModelDownloadService.ServerRecFileName => chRecServer,
            OcrModelDownloadService.RecFileName => chRecMobile,
            _ => null
        };
        string? recDict = resolved switch
        {
            OcrModelDownloadService.V6RecFileName => v6Dict,
            OcrModelDownloadService.ServerRecFileName or OcrModelDownloadService.RecFileName => chDict,
            _ => null
        };

        if (chRec != null && recDict != null)
        {
            _ocr.InitModels(detPath: detPath, clsPath: clsPath, recPath: chRec, keysPath: recDict);
            HasChineseModel = true;
            ActiveRecModelFileName = Path.GetFileName(chRec);
        }
        else
        {
            // 回退到自带的 latin 识别器（英文/数字可靠，中文不行）
            _ocr.InitModels(detPath: detPath, clsPath: clsPath, recPath: latinRec, keysPath: latinDict);
            HasChineseModel = false;
            ActiveRecModelFileName = Path.GetFileName(latinRec);
        }

        _initialized = true;
    }

    /// <summary>识别位图，返回按行排列的文本。GDI Bitmap → SkiaSharp SKBitmap。</summary>
    public OcrResult Recognize(Bitmap bitmap)
    {
        if (!_initialized || _ocr == null)
            throw new InvalidOperationException("OCR 服务未初始化。");

        using var skBitmap = ToSkBitmap(bitmap);
        var result = _ocr.Detect(skBitmap, OcrOptions);
        var lines = BuildAcceptedLines(result, out var dropped);
        if (EnableDebugOutput)
            WriteDebugOutput(skBitmap, result, lines, dropped);
        return new OcrResult(string.Join(Environment.NewLine, lines));
    }

    /// <summary>贴图文字层专用：同时返回字符级框，让高亮与选区贴合实际字形。</summary>
    private static readonly RapidOcrOptions LineOptions = OcrOptions with
    {
        ReturnWordBox = true,
        ReturnSingleCharBox = true,
    };

    /// <summary>识别位图并返回带文本框坐标的文本行（供贴图叠加透明可选文字层）。</summary>
    public IReadOnlyList<OcrTextLine> RecognizeLines(Bitmap bitmap)
    {
        if (!_initialized || _ocr == null)
            throw new InvalidOperationException("OCR 服务未初始化。");

        using var skBitmap = ToSkBitmap(bitmap);
        var result = _ocr.Detect(skBitmap, LineOptions);
        var lines = new List<OcrTextLine>();
        foreach (var block in result.TextBlocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text)) continue;
            var avg = block.CharScores is { Length: > 0 } scores ? scores.Average() : 1f;
            if (avg < EffectiveTextScore) continue;
            var pts = block.BoxPoints;
            if (pts is not { Length: >= 4 }) continue;
            var l = pts.Min(p => p.X);
            var t = pts.Min(p => p.Y);
            var r = pts.Max(p => p.X);
            var b = pts.Max(p => p.Y);
            if (r <= l || b <= t) continue;
            var bounds = System.Drawing.Rectangle.FromLTRB(l, t, r, b);
            lines.Add(new OcrTextLine(block.Text, bounds, BuildCharBoxes(block, bounds)));
        }
        // 按视觉从上到下排序，保证跨行拖选的拼接顺序与屏幕一致
        lines.Sort((a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
        return lines;
    }

    /// <summary>
    /// 从 RapidOcrNet 的 WordResults 提取字符级框；若字级框缺失则按行框均分兜底。
    /// 空格通常不产生 WordBox，复制时直接按行文本切片，因此不会漏空格。
    /// </summary>
    private static IReadOnlyList<OcrCharBox> BuildCharBoxes(TextBlock block, System.Drawing.Rectangle lineBounds)
    {
        var text = block.Text;
        var chars = new List<OcrCharBox>();
        var words = block.WordResults;
        if (words is { Length: > 0 })
        {
            var search = 0;
            foreach (var word in words)
            {
                if (string.IsNullOrEmpty(word.Text)) continue;
                var p = word.BoxPoints;
                if (p is not { Length: >= 4 }) continue;
                var l = p.Min(q => q.X);
                var t = p.Min(q => q.Y);
                var r = p.Max(q => q.X);
                var b = p.Max(q => q.Y);
                if (r <= l || b <= t) continue;
                var idx = text.IndexOf(word.Text, Math.Min(search, Math.Max(0, text.Length - 1)),
                    StringComparison.Ordinal);
                if (idx < 0) idx = text.IndexOf(word.Text, StringComparison.Ordinal);
                if (idx < 0) idx = Math.Min(search, Math.Max(0, text.Length - 1));
                search = Math.Min(text.Length, idx + word.Text.Length);
                chars.Add(new OcrCharBox(word.Text,
                    System.Drawing.Rectangle.FromLTRB(l, t, r, b), idx));
            }
            chars.Sort((a, b) => a.TextIndex.CompareTo(b.TextIndex));
        }

        if (chars.Count == 0)
        {
            var count = Math.Max(1, text.Length);
            var w = lineBounds.Width / (double)count;
            for (var i = 0; i < text.Length; i++)
            {
                chars.Add(new OcrCharBox(text[i].ToString(),
                    new System.Drawing.Rectangle(
                        (int)Math.Round(lineBounds.X + i * w), lineBounds.Y,
                        Math.Max(1, (int)Math.Round(w)), lineBounds.Height), i));
            }
        }
        return chars;
    }

    /// <summary>按 EffectiveTextScore 过滤候选块，与 RapidOcrNet 内置过滤规则保持一致。</summary>
    private static List<string> BuildAcceptedLines(RapidOcrNet.OcrResult result, out List<string> dropped)
    {
        var lines = new List<string>();
        dropped = new List<string>();
        foreach (var block in result.TextBlocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text)) continue;
            var avg = block.CharScores is { Length: > 0 } scores ? scores.Average() : 1f;
            if (avg < EffectiveTextScore)
            {
                dropped.Add($"\"{block.Text}\" avg={avg:F2}");
                continue;
            }
            lines.Add(block.Text);
        }
        return lines;
    }

    /// <summary>
    /// 调试输出：记录每个候选块的文本框、置信度与文本，并把检测框画回原图。
    /// 用于区分“检测漏框”和“框到了但识别/阈值过滤丢字”；任何失败都不影响识别主流程。
    /// </summary>
    private static void WriteDebugOutput(
        SKBitmap image, RapidOcrNet.OcrResult result, List<string> accepted,
        List<string> dropped)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SharpCapture", "ocr_debug");
            Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 输入 {image.Width}x{image.Height} " +
                          $"UnClip={OcrOptions.UnClipRatio:F1} ImgResize={OcrOptions.ImgResize} " +
                          $"候选块 {result.TextBlocks.Length}，保留 {accepted.Count}，阈值过滤 {dropped.Count}");
            for (var i = 0; i < result.TextBlocks.Length; i++)
            {
                var b = result.TextBlocks[i];
                var avg = b.CharScores is { Length: > 0 } s ? s.Average() : 1f;
                var min = b.CharScores is { Length: > 0 } s2 ? s2.Min() : 1f;
                var p = b.BoxPoints;
                var box = p.Length == 4 ? $"({p[0].X},{p[0].Y})-({p[2].X},{p[2].Y})" : "n/a";
                var status = avg < EffectiveTextScore ? "DROPPED" : "KEPT   ";
                sb.AppendLine($"  #{i} [{status}] box={box} boxScore={b.BoxScore:F2} " +
                              $"avg={avg:F2} min={min:F2} chars={b.Chars?.Length ?? 0} text=\"{b.Text}\"");
            }
            foreach (var d in dropped) sb.AppendLine($"  过滤: {d}");
            sb.AppendLine($"  结果: {string.Join(" | ", accepted)}");

            var logPath = Path.Combine(dir, "ocr_debug.log");
            TryRotate(logPath, MaxDebugLogBytes);
            File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);

            // 画框调试图：红框=保留，橙框=被置信度过滤，一眼看出少字发生在哪一步
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            var pngPath = Path.Combine(dir, $"ocr_{stamp}.png");
            using (var debugBmp = new SKBitmap(image.Info))
            using (var canvas = new SKCanvas(debugBmp))
            using (var img = SKImage.FromBitmap(image))
            {
                canvas.DrawImage(img, 0, 0, DebugSampling);
                using var paint = new SKPaint { IsStroke = true, StrokeWidth = 2 };
                foreach (var b in result.TextBlocks)
                {
                    var p = b.BoxPoints;
                    if (p.Length < 4) continue;
                    paint.Color = (b.CharScores is { Length: > 0 } s && s.Average() < EffectiveTextScore)
                        ? SKColors.Orange : SKColors.Red;
                    for (var i = 0; i < 4; i++)
                        canvas.DrawLine(p[i], p[(i + 1) % 4], paint);
                }
                using var fs = File.Create(pngPath);
                debugBmp.Encode(fs, SKEncodedImageFormat.Png, 90);
            }

            // 只保留最近 8 张调试图，避免长期使用堆积磁盘
            foreach (var old in Directory.GetFiles(dir, "ocr_*.png")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(MaxDebugImages))
            {
                try { File.Delete(old); } catch { /* 清理失败不影响识别 */ }
            }
        }
        catch { /* 调试输出失败绝不能影响 OCR 主流程 */ }
    }

    private static void TryRotate(string path, long maxBytes)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > maxBytes)
                File.Move(path, path + ".old", overwrite: true);
        }
        catch { /* 轮转失败不影响写入 */ }
    }

    private static SKBitmap ToSkBitmap(Bitmap src)
    {
        var info = new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var sk = new SKBitmap(info);
        var rect = new Rectangle(0, 0, src.Width, src.Height);
        var data = src.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            // 关键：SKBitmap.Bytes 返回的是像素数据的拷贝数组，写它不会改到位图本身（OCR 会看到全黑/空图识别不出文字）。
            // 必须写入 GetPixels() 指向的原生内存。
            var dst = sk.GetPixels();
            if (dst == IntPtr.Zero)
                throw new InvalidOperationException("无法获取 SKBitmap 像素内存。");

            var rowBytes = src.Width * 4;
            if (data.Stride == rowBytes)
            {
                // 行距一致：整体拷贝
                var buffer = new byte[rowBytes * src.Height];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                Marshal.Copy(buffer, 0, dst, buffer.Length);
            }
            else
            {
                // 行距不同：逐行拷贝，适配 SKBitmap 的 RowBytes
                var row = new byte[rowBytes];
                for (var y = 0; y < src.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(dst, y * info.RowBytes), rowBytes);
                }
            }
        }
        finally
        {
            src.UnlockBits(data);
        }
        return sk;
    }

    public void Dispose()
    {
        _ocr?.Dispose();
    }
}

/// <summary>简化的 OCR 结果（只要文本，屏蔽 RapidOcrNet 的具体类型）</summary>
public sealed record OcrResult(string Text)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
}
