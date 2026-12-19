using System.IO;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 本地 GGUF 模型安装服务：把用户从网上下载的 .gguf 文件校验并安装到
/// 程序安装目录\Models\，供翻译引擎使用。
/// 复制过程写到 .importing 临时文件，完成后再原子改名，避免半截文件被当成完整模型。
/// </summary>
public static class LocalModelInstaller
{
    /// <summary>
    /// 校验是否为合法的 GGUF 文件：扩展名 .gguf、存在、非空、文件头为 "GGUF" + 版本 1~3。
    /// </summary>
    public static bool IsValidGguf(string path, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "文件不存在。";
            return false;
        }
        if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            error = "只支持 .gguf 格式的模型文件（不是 GGUF 的 .bin/.safetensors/.onnx 等无法使用）。";
            return false;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 8)
            {
                error = "文件过小，不是有效的 GGUF 模型。";
                return false;
            }

            var header = new byte[8];
            var read = fs.Read(header, 0, header.Length);
            if (read < 8 || header[0] != 'G' || header[1] != 'G' || header[2] != 'U' || header[3] != 'F')
            {
                error = "文件头不是 GGUF，可能未下载完整或不是 GGUF 模型。";
                return false;
            }

            var version = BitConverter.ToUInt32(header, 4);
            if (version < 1 || version > 3)
            {
                error = $"不支持的 GGUF 版本（v{version}），请使用 llama.cpp 导出的标准 GGUF 模型。";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "读取模型文件失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 安装本地模型到模型目录，返回最终文件路径。
    /// 若源文件已经在模型目录内，则直接返回，不复制。
    /// </summary>
    public static string Install(string sourcePath, string modelsDir, IProgress<string>? progress = null)
    {
        if (!IsValidGguf(sourcePath, out var error))
            throw new InvalidDataException(error);

        Directory.CreateDirectory(modelsDir);
        var fileName = Path.GetFileName(sourcePath);
        var destPath = Path.Combine(modelsDir, fileName);

        var srcFull = Path.GetFullPath(sourcePath);
        var dstFull = Path.GetFullPath(destPath);
        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report("模型已在模型目录中，直接启用");
            return destPath;
        }

        var tempPath = destPath + ".importing";
        var total = new FileInfo(sourcePath).Length;
        progress?.Report($"正在复制模型（{FormatSize(total)}）…");

        try
        {
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long copied = 0;
                int lastPercent = -1;
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, read);
                    copied += read;
                    if (total > 0)
                    {
                        var percent = (int)(copied * 100 / total);
                        if (percent != lastPercent && percent / 5 != lastPercent / 5)
                        {
                            lastPercent = percent;
                            progress?.Report($"正在复制模型 {percent}%（{FormatSize(copied)} / {FormatSize(total)}）…");
                        }
                    }
                }
                dst.Flush(true);
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tempPath, destPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            throw;
        }

        progress?.Report("模型导入完成");
        return destPath;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F0} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}
