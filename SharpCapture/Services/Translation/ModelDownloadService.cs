using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 翻译模型下载服务：首次使用时从 hf-mirror 镜像下载 GGUF 到安装目录\Models\，
/// 支持进度回调、取消、文件大小校验、断点续传与低速重试。
/// 临时文件带 GUID，避免残留/杀软锁文件导致下载失败。
/// </summary>
public sealed class ModelDownloadService
{
    private sealed record ModelDownloadSource(string Name, string Url);

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly TranslateConfig _config;
    private readonly string _modelPath;
    private readonly string _tempPath;

    public ModelDownloadService(TranslateConfig config)
    {
        _config = config;
        var dir = ModelLocator.GetModelsDirectory();
        _modelPath = config.GetModelPath(dir);
        // 每次下载用独立临时文件，避免上次失败残留的 .download 被占用/覆盖
        _tempPath = _modelPath + ".download." + Guid.NewGuid().ToString("N");
    }

    /// <summary>模型是否已存在且大小合理</summary>
    public bool IsModelReady()
    {
        if (!File.Exists(_modelPath)) return false;
        if (_config.ExpectedFileSize <= 0) return true;
        var actual = new FileInfo(_modelPath).Length;
        // 允许 5% 误差（不同量化版本大小略有差异）
        return Math.Abs(actual - _config.ExpectedFileSize) < _config.ExpectedFileSize * 0.05;
    }

    public string ModelPath => _modelPath;

    /// <summary>
    /// 下载模型。progress 回调 (百分比, 状态文本)。返回最终路径。
    /// </summary>
    public async Task<string> DownloadAsync(
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsModelReady()) return _modelPath;

        // 清理旧版遗留的固定名 .download 文件；删不掉就忽略，新下载用独立文件名不受影响
        TryDeleteOldTempFiles();

        var sources = BuildDownloadSources(_config);
        Exception? lastError = null;

        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
        {
            var source = sources[sourceIndex];
            var url = source.Url;

            // 同一个 URL 最多重试 3 次，重试时从已下载字节处续传
            for (var retry = 1; retry <= 3; retry++)
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromMinutes(30)); // 单次连接总上限，防止彻底卡死

                // 独立看门狗：超过 15 秒没有收到任何字节就取消本次连接。
                // 只有 ReadAsync 返回时才做测速是不够的——连接彻底停住时 ReadAsync 会一直挂起。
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
                    var resumeFrom = File.Exists(_tempPath) ? new FileInfo(_tempPath).Length : 0;
                    progress?.Report((0, $"正在从 {source.Name} 下载…（源 {sourceIndex + 1}/{sources.Count}，第 {retry} 次）"));

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (resumeFrom > 0) request.Headers.Range = new RangeHeaderValue(resumeFrom, null);

                    using var response = await HttpClient.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);

                    // 服务器不支持断点续传时，从头下载
                    if (resumeFrom > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    {
                        DeleteWithRetry(_tempPath);
                        resumeFrom = 0;
                        using var fresh = new HttpRequestMessage(HttpMethod.Get, url);
                        response.Dispose();
                        using var response2 = await HttpClient.SendAsync(
                            fresh, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                        return await DownloadStreamAsync(response2, resumeFrom, progress, attemptCts.Token, MarkAlive);
                    }

                    response.EnsureSuccessStatusCode();
                    return await DownloadStreamAsync(response, resumeFrom, progress, attemptCts.Token, MarkAlive);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    progress?.Report((-1, $"下载中断：{ex.Message}；正在重试（{retry}/3）…"));
                    try { await Task.Delay(1000 * retry, ct); } catch (OperationCanceledException) { throw; }
                }
                finally
                {
                    watchdogCts.Cancel();
                    try { await watchdog; } catch { /* 看门狗已结束 */ }
                }
            }
        }

        DeleteWithRetry(_tempPath);
        throw new IOException("模型下载失败：" + (lastError?.Message ?? "未知错误") +
                              "。可手动下载模型后用「选择本地模型…」导入。");
    }

    /// <summary>读取响应流并写入临时文件；低速时抛异常触发换源/重试。</summary>
    private async Task<string> DownloadStreamAsync(
        HttpResponseMessage response,
        long resumeFrom,
        IProgress<(int percent, string status)>? progress,
        CancellationToken ct,
        Action markAlive)
    {
        var contentLength = response.Content.Headers.ContentLength;
        var totalBytes = resumeFrom + (contentLength ?? 0);
        if (totalBytes <= 0) totalBytes = _config.ExpectedFileSize;

        await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(
            _tempPath,
            resumeFrom > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.Read, 81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = resumeFrom;
        long bytesThisAttempt = 0;
        var lastPercent = -1;
        var lastReportSecond = -1;
        var sw = Stopwatch.StartNew();

        while (true)
        {
            var read = await contentStream.ReadAsync(buffer, ct);
            if (read == 0) break;
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;
            bytesThisAttempt += read;
            markAlive();

            // 12 秒后平均速度仍低于 80KB/s，判定为停滞，交给外层重试/换源
            var elapsed = sw.Elapsed.TotalSeconds;
            if (elapsed >= 12 && bytesThisAttempt / elapsed < 80 * 1024)
                throw new IOException("下载速度过慢或已停滞");

            var speed = elapsed > 0.5 ? bytesThisAttempt / elapsed : 0;
            var speedText = speed >= 1024 * 1024
                ? $"{speed / 1024 / 1024:F2} MB/s"
                : $"{speed / 1024:F0} KB/s";

            if (totalBytes > 0)
            {
                var percent = (int)(totalRead * 100 / totalBytes);
                var second = (int)elapsed;
                if ((percent != lastPercent && percent % 2 == 0) || second != lastReportSecond)
                {
                    lastPercent = percent;
                    lastReportSecond = second;
                    progress?.Report((percent, $"{FormatSize(totalRead)} / {FormatSize(totalBytes)}  {speedText}"));
                }
            }
        }

        await fileStream.FlushAsync(ct);
        await fileStream.DisposeAsync();

        if (_config.ExpectedFileSize > 0)
        {
            var actual = new FileInfo(_tempPath).Length;
            if (Math.Abs(actual - _config.ExpectedFileSize) >= _config.ExpectedFileSize * 0.05)
            {
                DeleteWithRetry(_tempPath);
                throw new IOException($"模型文件不完整：期望 {FormatSize(_config.ExpectedFileSize)}，实际 {FormatSize(actual)}");
            }
        }

        MoveWithRetry(_tempPath, _modelPath);
        progress?.Report((100, "模型下载完成"));
        return _modelPath;
    }

    private static IReadOnlyList<ModelDownloadSource> BuildDownloadSources(TranslateConfig config)
    {
        var list = new List<ModelDownloadSource>();
        var primary = string.Format(config.DownloadUrlTemplate, config.GgufFileName);
        var isDefault = string.Equals(config.GgufFileName, TranslateConfig.DefaultGgufFileName,
            StringComparison.OrdinalIgnoreCase);

        if (isDefault)
        {
            // 魔搭社区：国内直连，实测支持 Range 断点续传，作为首选源
            list.Add(new ModelDownloadSource("魔搭社区",
                $"https://www.modelscope.cn/models/qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/master/{config.GgufFileName}"));
        }

        if (!string.IsNullOrWhiteSpace(primary)) list.Add(new ModelDownloadSource("hf-mirror", primary));

        // 同一个镜像加 download=true 参数再试一次，有时可绕开 CDN 缓存卡住的连接
        if (!primary.Contains("download=true", StringComparison.OrdinalIgnoreCase))
        {
            var sep = primary.Contains('?') ? '&' : '?';
            list.Add(new ModelDownloadSource("hf-mirror 下载模式", primary + sep + "download=true"));
        }

        // 官方源作为最后兜底（国内可能不通）
        if (isDefault)
        {
            list.Add(new ModelDownloadSource("huggingface 官方",
                $"https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/{config.GgufFileName}"));
        }

        return list.Count == 0
            ? new[] { new ModelDownloadSource("默认源", primary) }
            : list.ToArray();
    }

    private void TryDeleteOldTempFiles()
    {
        try
        {
            var dir = Path.GetDirectoryName(_modelPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*.download*"))
                DeleteWithRetry(f);
        }
        catch { /* 清理失败不影响本次下载 */ }
    }

    private static void DeleteWithRetry(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (IOException)
            {
                if (i < 4) Thread.Sleep(200 * (i + 1));
            }
        }
    }

    private static void MoveWithRetry(string source, string destination)
    {
        IOException? last = null;
        for (var i = 0; i < 5; i++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                last = ex;
                if (i < 4) Thread.Sleep(200 * (i + 1));
            }
        }
        throw new IOException("无法写入模型文件（可能被其他程序占用）：" + last?.Message, last);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F0} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}
