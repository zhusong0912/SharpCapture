using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using RapidOcrNet;
using SkiaSharp;

namespace SharpCapture.Services;

/// <summary>
/// OCR 识别服务：封装 RapidOcrNet，把 Bitmap 转成识别文本。
/// 默认 models/v5/ 自带 latin（英文）识别器；中文识别器需额外下载，
/// 存在则用中文，否则回退 latin（此时中文截图会识别不准，由上层提示）。
/// </summary>
public sealed class OcrService : IDisposable
{
    private RapidOcr? _ocr;
    private bool _initialized;
    private readonly string _language;

    public OcrService(string language = "ch")
    {
        _language = language;
    }

    /// <summary>是否已加载中文识别模型</summary>
    public bool HasChineseModel { get; private set; }

    public void Initialize()
    {
        if (_initialized) return;

        _ocr = new RapidOcr();
        var modelsDir = Path.Combine(AppContext.BaseDirectory, "models", "v5");

        var detPath = Path.Combine(modelsDir, "ch_PP-OCRv5_mobile_det.onnx");
        var clsPath = Path.Combine(modelsDir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx");
        var latinRec = Path.Combine(modelsDir, "latin_PP-OCRv5_rec_mobile_infer.onnx");
        var latinDict = Path.Combine(modelsDir, "ppocrv5_latin_dict.txt");

        // 中文识别器（可选下载）。存在则优先用中文。
        var chRec = Path.Combine(modelsDir, "ch_PP-OCRv5_rec_mobile_infer.onnx");
        var chDict = Path.Combine(modelsDir, "ppocrv5_ch_dict.txt");

        if (_language.Equals("ch", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(chRec) && File.Exists(chDict))
        {
            _ocr.InitModels(detPath: detPath, clsPath: clsPath, recPath: chRec, keysPath: chDict);
            HasChineseModel = true;
        }
        else
        {
            // 回退到自带的 latin 识别器（英文/数字可靠，中文不行）
            _ocr.InitModels(detPath: detPath, clsPath: clsPath, recPath: latinRec, keysPath: latinDict);
            HasChineseModel = false;
        }

        _initialized = true;
    }

    /// <summary>识别位图，返回按行排列的文本。GDI Bitmap → SkiaSharp SKBitmap。</summary>
    public OcrResult Recognize(Bitmap bitmap)
    {
        if (!_initialized || _ocr == null)
            throw new InvalidOperationException("OCR 服务未初始化。");

        using var skBitmap = ToSkBitmap(bitmap);
        var result = _ocr.Detect(skBitmap, RapidOcrOptions.Default);
        return new OcrResult(result.StrRes);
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
