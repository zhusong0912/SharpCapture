using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 中文 OCR 识别模型下载服务：支持 3 种识别模型按需下载与校验。
/// - mobile：PP-OCRv5 中文小模型（约 16MB）+ 字典（约 74KB），随安装包分发，默认使用；
/// - server：PP-OCRv5 server（约 84MB），识别不准时可在设置页手动下载；
/// - v6：PP-OCRv6 medium（约 76MB），字典随包分发，识别不准时可在设置页手动下载。
/// 程序启动不会自动下载高精度模型；下载完成由设置页自动切换并立即生效。
/// 优先 hf-mirror 镜像，失败回退 ModelScope。
///
/// 可靠性要点（与 ModelDownloadService 对齐）：
/// 1) 临时文件带 GUID，避免残留/杀软锁文件导致覆盖失败；
/// 2) 每个 URL 最多重试 3 次，失败后用 Range 从已下载字节处断点续传；
/// 3) 独立看门狗：15 秒无新字节就取消本次连接（否则挂起的 ReadAsync 永不返回）；
/// 4) 12 秒平均速度低于 80KB/s 判定为停滞，交给外层重试/换源；单次连接 10 分钟硬超时。
/// </summary>
public sealed class OcrModelDownloadService
{
    /// <summary>模型选择配置键：默认最小模型（随包自带）</summary>
    public const string ModelKeyMobile = "mobile";
    /// <summary>模型选择配置键：PP-OCRv5 server 高精度模型</summary>
    public const string ModelKeyServer = "server";
    /// <summary>模型选择配置键：PP-OCRv6 medium 高精度模型</summary>
    public const string ModelKeyV6 = "v6";

    public const string RecFileName = "ch_PP-OCRv5_rec_mobile_infer.onnx";
    public const string DictFileName = "ppocrv5_ch_dict.txt";
    /// <summary>可选高精度中文识别模型（约 84MB），按需手动下载，不随安装包分发</summary>
    public const string ServerRecFileName = "ch_PP-OCRv5_rec_server.onnx";
    /// <summary>可选高精度中文识别模型（PP-OCRv6 medium，约 76MB），按需手动下载，不随安装包分发。</summary>
    public const string V6RecFileName = "PP-OCRv6_rec_medium.onnx";
    /// <summary>v6 字典随安装包分发在 models\v6 目录（约 75KB）</summary>
    public const string V6DictFileName = "ppocrv6_dict.txt";

    // 只做下限校验（>10MB / >80MB / >70MB / >20KB），避免词典小改动导致误判
    private const long MinRecSize = 10_000_000;
    private const long MinDictSize = 20_000;
    private const long MinServerRecSize = 80_000_000;
    private const long MinV6RecSize = 70_000_000;
    private const string ServerRecSha256 = "e09385400eaaaef34ceff54aeb7c4f0f1fe014c27fa8b9905d4709b65746562a";
    private const string V6RecSha256 = "eef444829dbbe18d7fea59a3f6eb75647518d2b3a9568d27c92e42940204894b";

    private static readonly string[] ServerRecUrls =
    {
        "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_server.onnx",
        "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_server.onnx"
    };

    private static readonly string[] V6RecUrls =
    {
        "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_medium.onnx",
        "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master/onnx/PP-OCRv6/rec/PP-OCRv6_rec_medium.onnx"
    };

    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        // ModelScope 的 CDN 会拒绝没有 User-Agent 的请求（直接 403），必须显式带上
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SharpCapture/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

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

    /// <summary>v6 模型目录：exe 目录\models\v6</summary>
    public static string GetV6ModelDirectory()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "models", "v6");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>PP-OCRv5 server 高精度模型是否已下载完成且字典存在</summary>
    public bool IsServerReady()
    {
        var dir = GetModelDirectory();
        var rec = Path.Combine(dir, ServerRecFileName);
        return File.Exists(rec) && new FileInfo(rec).Length >= MinServerRecSize && File.Exists(Path.Combine(dir, DictFileName));
    }

    /// <summary>高精度中文识别模型（PP-OCRv6 medium）是否已下载完成且字典存在</summary>
    public bool IsV6Ready()
    {
        var dir = GetV6ModelDirectory();
        var rec = Path.Combine(dir, V6RecFileName);
        var dict = Path.Combine(dir, V6DictFileName);
        return File.Exists(rec) && new FileInfo(rec).Length >= MinV6RecSize && File.Exists(dict);
    }

    /// <summary>指定模型是否已完整就绪（含对应字典）</summary>
    public bool IsReadyFor(string modelKey) => modelKey switch
    {
        ModelKeyV6 => IsV6Ready(),
        ModelKeyServer => IsServerReady(),
        _ => IsReady()
    };

    /// <summary>指定模型键对应的识别模型文件名（供设置页显示）</summary>
    public static string GetRecFileName(string modelKey) => modelKey switch
    {
        ModelKeyV6 => V6RecFileName,
        ModelKeyServer => ServerRecFileName,
        _ => RecFileName
    };

    /// <summary>按模型键手动下载（设置页调用；移动端默认模型已随包分发，无需下载）</summary>
    public Task DownloadModelAsync(
        string modelKey,
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (modelKey.Equals(ModelKeyV6, StringComparison.OrdinalIgnoreCase))
            return DownloadV6Async(progress, ct);
        if (modelKey.Equals(ModelKeyServer, StringComparison.OrdinalIgnoreCase))
            return DownloadServerAsync(progress, ct);
        return DownloadAsync(progress, ct);
    }

    /// <summary>手动下载高精度中文识别模型（PP-OCRv6 medium，约 76MB）。不删除其他已安装的模型。</summary>
    public async Task DownloadV6Async(
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsV6Ready())
        {
            progress?.Report((100, "PP-OCRv6 medium 模型已就绪"));
            return;
        }

        var dir = GetV6ModelDirectory();
        TryDeleteOldTempFiles(dir);

        await DownloadOneAsync(
            Path.Combine(dir, V6RecFileName), V6RecUrls, MinV6RecSize,
            "PP-OCRv6 medium 识别模型", 0, 1, progress, ct, V6RecSha256);

        progress?.Report((100, "PP-OCRv6 medium 模型下载完成"));
    }

    /// <summary>手动下载旧版高精度中文识别模型（PP-OCRv5 server，约 84MB）。不删除其他已安装的模型。</summary>
    public async Task DownloadServerAsync(
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsServerReady())
        {
            progress?.Report((100, "PP-OCRv5 server 模型已就绪"));
            return;
        }

        var dir = GetModelDirectory();
        TryDeleteOldTempFiles(dir);

        await DownloadOneAsync(
            Path.Combine(dir, ServerRecFileName), ServerRecUrls, MinServerRecSize,
            "PP-OCRv5 server 识别模型", 0, 1, progress, ct, ServerRecSha256);

        progress?.Report((100, "PP-OCRv5 server 模型下载完成"));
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
        TryDeleteOldTempFiles(dir);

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
        IProgress<(int percent, string status)>? progress, CancellationToken ct,
        string? expectedSha256 = null)
    {
        // 每次下载使用独立临时文件，避免旧版固定名残留被占用/覆盖
        var tempPath = destPath + ".download." + Guid.NewGuid().ToString("N");
        Exception? lastError = null;
        var lastOverallPercent = fileIndex * 100 / fileCount;

        try
        {
            for (var urlIndex = 0; urlIndex < urls.Length; urlIndex++)
            {
                var url = urls[urlIndex];

                // 同一个 URL 最多重试 3 次，重试时从已下载字节处续传
                for (var retry = 1; retry <= 3; retry++)
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromMinutes(10)); // 单次连接硬上限

                    // 独立看门狗：超过 15 秒没有任何新字节就取消本次连接
                    long lastTicks = DateTime.UtcNow.Ticks;
                    using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var watchdog = Task.Run(async () =>
                    {
                        try
                        {
                            while (!watchdogCts.IsCancellationRequested)
                            {
                                await Task.Delay(1000, watchdogCts.Token);
                                if (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastTicks) >= TimeSpan.FromSeconds(15).Ticks)
                                {
                                    attemptCts.Cancel();
                                    return;
                                }
                            }
                        }
                        catch (OperationCanceledException) { /* 正常结束 */ }
                    });
                    void MarkAlive() => Interlocked.Exchange(ref lastTicks, DateTime.UtcNow.Ticks);

                    try
                    {
                        var resumeFrom = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
                        progress?.Report((lastOverallPercent,
                            $"正在从源 {urlIndex + 1}/{urls.Length} 下载{label}…（第 {retry} 次）"));

                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        if (resumeFrom > 0) request.Headers.Range = new RangeHeaderValue(resumeFrom, null);

                        using var response = await HttpClient.SendAsync(
                            request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);

                        // 服务器不支持断点续传时，从头下载
                        if (resumeFrom > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                        {
                            TryDeleteFile(tempPath);
                            resumeFrom = 0;
                            using var fresh = new HttpRequestMessage(HttpMethod.Get, url);
                            response.Dispose();
                            using var response2 = await HttpClient.SendAsync(
                                fresh, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                            response2.EnsureSuccessStatusCode();
                            await StreamToTempAsync(response2, tempPath, resumeFrom, label, fileIndex, fileCount,
                                progress, MarkAlive, percent => lastOverallPercent = percent, attemptCts.Token);
                        }
                        else
                        {
                            response.EnsureSuccessStatusCode();
                            await StreamToTempAsync(response, tempPath, resumeFrom, label, fileIndex, fileCount,
                                progress, MarkAlive, percent => lastOverallPercent = percent, attemptCts.Token);
                        }

                        var actual = new FileInfo(tempPath).Length;
                        if (actual < minSize)
                        {
                            TryDeleteFile(tempPath);
                            lastError = new IOException($"{label}文件不完整（{FormatSize(actual)}）");
                            continue; // 重试当前 URL
                        }

                        if (!string.IsNullOrEmpty(expectedSha256))
                        {
                            var actualHash = await ComputeSha256Async(tempPath, attemptCts.Token);
                            if (!actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                TryDeleteFile(tempPath);
                                lastError = new IOException($"{label}文件校验失败（SHA256 不匹配）");
                                break; // 换下一个下载源，避免重复下载同一坏文件
                            }
                        }

                        if (File.Exists(destPath)) TryDeleteFile(destPath);
                        File.Move(tempPath, destPath);
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw; // 用户取消：直接向上抛
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        progress?.Report((lastOverallPercent, $"{label}下载中断：{ex.Message}；正在重试（{retry}/3）…"));
                        try { await Task.Delay(1000 * retry, ct); }
                        catch (OperationCanceledException) { throw; }
                    }
                    finally
                    {
                        watchdogCts.Cancel();
                        try { await watchdog; } catch { /* 看门狗已结束 */ }
                    }
                }
            }

            throw new IOException($"{label}失败：{lastError?.Message}", lastError);
        }
        finally
        {
            // 失败/取消时清理本次临时文件；成功时已被 Move 走，这里尝试删除是安全的
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>把响应流写入临时文件（支持续传追加），并做低速检测与进度上报。</summary>
    private static async Task StreamToTempAsync(
        HttpResponseMessage response, string tempPath, long resumeFrom, string label,
        int fileIndex, int fileCount,
        IProgress<(int percent, string status)>? progress,
        Action markAlive, Action<int> saveOverallPercent, CancellationToken ct)
    {
        var contentLength = response.Content.Headers.ContentLength;
        var totalBytes = resumeFrom + (contentLength ?? 0);

        await using var src = await response.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(
            tempPath,
            resumeFrom > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = resumeFrom;
        long bytesThisAttempt = 0;
        var lastPercent = -1;
        var sw = Stopwatch.StartNew();

        while (true)
        {
            var read = await src.ReadAsync(buffer, ct);
            if (read == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;
            bytesThisAttempt += read;
            markAlive();

            // 12 秒后平均速度仍低于 80KB/s，判定为停滞，交给外层重试/换源
            var elapsed = sw.Elapsed.TotalSeconds;
            if (elapsed >= 12 && bytesThisAttempt / elapsed < 80 * 1024)
                throw new IOException("下载速度过慢或已停滞");

            if (totalBytes > 0)
            {
                var filePercent = (int)(totalRead * 100 / totalBytes);
                if (filePercent != lastPercent && filePercent % 2 == 0)
                {
                    lastPercent = filePercent;
                    var overall = (fileIndex * 100 + filePercent) / fileCount;
                    saveOverallPercent(overall);
                    progress?.Report((overall, $"{label} {FormatSize(totalRead)} / {FormatSize(totalBytes)}"));
                }
            }
        }
        await dst.FlushAsync(ct);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await fs.ReadAsync(buffer, ct)) > 0)
            sha.TransformBlock(buffer, 0, read, null, 0);
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>清理旧版固定名 .download 残留文件；删不掉就忽略</summary>
    private static void TryDeleteOldTempFiles(string dir)
    {
        try
        {
            foreach (var pattern in new[] { "*.download", "*.download.*" })
                foreach (var path in Directory.EnumerateFiles(dir, pattern))
                    TryDeleteFile(path);
        }
        catch { /* 忽略清理失败 */ }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 忽略删除失败（可能被占用） */ }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes / 1024.0 / 1024:F1} MB";
    }
}
