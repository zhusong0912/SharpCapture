using System.IO;
using System.Net.Http;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 翻译模型下载服务：首次使用时从 hf-mirror 镜像下载 GGUF 到安装目录\Models\，
/// 支持进度回调、取消、文件大小校验。下载到 .download 临时文件，完成后原子改名，
/// 避免中断留下半截文件被误当成完整模型。
/// </summary>
public sealed class ModelDownloadService
{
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
        _tempPath = _modelPath + ".download";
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

        var url = string.Format(_config.DownloadUrlTemplate, _config.GgufFileName);
        progress?.Report((0, $"正在连接镜像服务器…"));

        using var response = await HttpClient.GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? _config.ExpectedFileSize;
        await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(
            _tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
            81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = 0;
        int lastPercent = -1;
        while (true)
        {
            var read = await contentStream.ReadAsync(buffer, ct);
            if (read == 0) break;
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;

            if (totalBytes > 0)
            {
                var percent = (int)(totalRead * 100 / totalBytes);
                if (percent != lastPercent && percent % 2 == 0)
                {
                    lastPercent = percent;
                    progress?.Report((percent, FormatSize(totalRead) + " / " + FormatSize(totalBytes)));
                }
            }
        }

        await fileStream.FlushAsync(ct);
        fileStream.Close();

        // 校验大小
        if (_config.ExpectedFileSize > 0)
        {
            var actual = new FileInfo(_tempPath).Length;
            if (Math.Abs(actual - _config.ExpectedFileSize) >= _config.ExpectedFileSize * 0.05)
            {
                File.Delete(_tempPath);
                throw new IOException($"模型文件不完整：期望 {FormatSize(_config.ExpectedFileSize)}，实际 {FormatSize(actual)}");
            }
        }

        // 原子改名：临时文件 → 正式文件
        if (File.Exists(_modelPath)) File.Delete(_modelPath);
        File.Move(_tempPath, _modelPath);

        progress?.Report((100, "模型下载完成"));
        return _modelPath;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F0} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}
