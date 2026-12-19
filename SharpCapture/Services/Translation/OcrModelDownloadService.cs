using System.IO;
using System.Net.Http;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 中文 OCR 识别模型下载服务：PP-OCRv5 中文识别模型（约 16MB）+ 字典（约 74KB）。
/// RapidOcrNet 只自带英文(latin)识别器，中文截图必须额外下载中文识别模型才能识别。
/// 文件放到 exe 目录的 models\v5\ 下（与 RapidOcrNet 自带模型同目录），下载后用 OcrService 自动优先加载。
/// 优先 hf-mirror 镜像，失败回退 ModelScope。
/// </summary>
public sealed class OcrModelDownloadService
{
    public const string RecFileName = "ch_PP-OCRv5_rec_mobile_infer.onnx";
    public const string DictFileName = "ppocrv5_ch_dict.txt";

    // 只做下限校验（>10MB / >20KB），避免词典小改动导致误判
    private const long MinRecSize = 10_000_000;
    private const long MinDictSize = 20_000;

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static readonly (string File, string[] Urls, long MinSize)[] Files =
    {
        (RecFileName, new[]
        {
            "https://hf-mirror.com/ogkalu/ppocr-v5-onnx/resolve/main/ch_PP-OCRv5_rec_mobile_infer.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.9.1/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx"
        }, MinRecSize),
        (DictFileName, new[]
        {
            "https://hf-mirror.com/ogkalu/ppocr-v5-onnx/resolve/main/ppocrv5_dict.txt",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.9.1/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt"
        }, MinDictSize)
    };

    /// <summary>OCR 模型目录：exe 目录\models\v5（与 OcrService 保持一致）</summary>
    public static string GetModelDirectory()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>中文识别模型与字典是否都已安装</summary>
    public bool IsReady()
    {
        var dir = GetModelDirectory();
        foreach (var f in Files)
        {
            var path = Path.Combine(dir, f.File);
            if (!File.Exists(path) || new FileInfo(path).Length < f.MinSize)
                return false;
        }
        return true;
    }

    /// <summary>
    /// 下载并安装中文 OCR 识别模型。progress 回调 (总百分比, 状态文本)。
    /// </summary>
    public async Task DownloadAsync(
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsReady())
        {
            progress?.Report((100, "中文 OCR 模型已就绪"));
            return;
        }

        var dir = GetModelDirectory();
        var fileCount = Files.Length;
        for (var i = 0; i < fileCount; i++)
        {
            var (file, urls, minSize) = Files[i];
            var destPath = Path.Combine(dir, file);
            var label = i == 0 ? "正在下载中文识别模型" : "正在下载字典";
            await DownloadOneAsync(destPath, urls, minSize, label, i, fileCount, progress, ct);
        }

        progress?.Report((100, "中文 OCR 模型下载完成"));
    }

    private static async Task DownloadOneAsync(
        string destPath, string[] urls, long minSize, string label,
        int fileIndex, int fileCount,
        IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var tempPath = destPath + ".download";
        Exception? lastError = null;

        foreach (var url in urls)
        {
            try
            {
                using var response = await HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                await using var src = await response.Content.ReadAsStreamAsync(ct);
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int lastPercent = -1;
                    while (true)
                    {
                        var read = await src.ReadAsync(buffer, ct);
                        if (read == 0) break;
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        readTotal += read;

                        if (totalBytes > 0)
                        {
                            var filePercent = (int)(readTotal * 100 / totalBytes);
                            if (filePercent != lastPercent && filePercent % 2 == 0)
                            {
                                lastPercent = filePercent;
                                var overall = (fileIndex * 100 + filePercent) / fileCount;
                                progress?.Report((overall, $"{label} {FormatSize(readTotal)} / {FormatSize(totalBytes)}"));
                            }
                        }
                    }
                    await dst.FlushAsync(ct);
                }

                var actual = new FileInfo(tempPath).Length;
                if (actual < minSize)
                {
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                    lastError = new IOException($"{label}文件不完整（{FormatSize(actual)}）");
                    continue;
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);
                return;
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            }
        }

        throw new IOException($"{label}失败：{lastError?.Message}", lastError);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes / 1024.0 / 1024:F1} MB";
    }
}
