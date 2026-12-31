using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace SharpCapture.Services;

/// <summary>
/// 截图输出辅助（P0-5 / P0-12）：统一按配置的保存格式（PNG/JPG/BMP）、JPG 质量、
/// 自动保存目录与文件名模板落盘，避免各处写死 PNG。
/// </summary>
public static class CaptureExport
{
    public static string NormalizeFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => "jpg",
        "bmp" => "bmp",
        _ => "png"
    };

    public static string GetExtension(string? format) => NormalizeFormat(format) switch
    {
        "jpg" => ".jpg",
        "bmp" => ".bmp",
        _ => ".png"
    };

    public static string GetDialogFilter(string? format) => NormalizeFormat(format) switch
    {
        "jpg" => "JPG 图片|*.jpg",
        "bmp" => "BMP 图片|*.bmp",
        _ => "PNG 图片|*.png"
    };

    public static string GetFormatName(string? format) => NormalizeFormat(format) switch
    {
        "jpg" => "JPG",
        "bmp" => "BMP",
        _ => "PNG"
    };

    public static ImageFormat GetImageFormat(string? format) => NormalizeFormat(format) switch
    {
        "jpg" => ImageFormat.Jpeg,
        "bmp" => ImageFormat.Bmp,
        _ => ImageFormat.Png
    };

    public static int GetJpegQuality() => Math.Clamp(AppState.Config?.JpegQuality ?? 90, 60, 100);

    /// <summary>按配置格式保存；JPG 使用配置的质量（默认 90）</summary>
    public static void Save(Bitmap bitmap, string path, string? format = null)
    {
        var fmt = NormalizeFormat(format ?? AppState.Config?.SaveFormat);
        if (fmt == "jpg")
        {
            try
            {
                var encoder = ImageCodecInfo.GetImageEncoders()
                    .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                if (encoder != null)
                {
                    using var parameters = new EncoderParameters(1);
                    parameters.Param[0] = new EncoderParameter(Encoder.Quality, GetJpegQuality());
                    bitmap.Save(path, encoder, parameters);
                    return;
                }
            }
            catch
            {
                // 编码参数异常时回退普通保存
            }
            bitmap.Save(path, ImageFormat.Jpeg);
            return;
        }
        bitmap.Save(path, fmt == "bmp" ? ImageFormat.Bmp : ImageFormat.Png);
    }

    /// <summary>按模板生成文件名（不含扩展名）；非法文件名字符替换为下划线</summary>
    public static string RenderFileName(string? template, int width, int height)
    {
        var now = DateTime.Now;
        var t = string.IsNullOrWhiteSpace(template) ? "{yyyyMMdd_HHmmss}_{w}x{h}" : template;
        var name = t
            .Replace("{yyyyMMdd_HHmmss}", now.ToString("yyyyMMdd_HHmmss"))
            .Replace("{yyyy-MM-dd}", now.ToString("yyyy-MM-dd"))
            .Replace("{yyyyMMdd}", now.ToString("yyyyMMdd"))
            .Replace("{HHmmss}", now.ToString("HHmmss"))
            .Replace("{w}", width.ToString())
            .Replace("{h}", height.ToString())
            .Trim();
        if (name.Length == 0) name = $"SharpCapture_{now:yyyyMMdd_HHmmss}";
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    /// <summary>自动保存目录：配置目录为空时回退到「图片\SharpCapture」</summary>
    public static string ResolveAutoSaveDirectory()
    {
        var dir = AppState.Config?.AutoSaveDir;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "SharpCapture");
        }
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>按模板与配置格式直接保存到自动保存目录，返回实际路径</summary>
    public static string SaveToAutoFolder(Bitmap bitmap)
    {
        var dir = ResolveAutoSaveDirectory();
        var ext = GetExtension(AppState.Config?.SaveFormat);
        var baseName = RenderFileName(AppState.Config?.NameTemplate, bitmap.Width, bitmap.Height);
        var path = Path.Combine(dir, baseName + ext);
        var index = 1;
        while (File.Exists(path))
            path = Path.Combine(dir, $"{baseName}_{index++}{ext}");
        Save(bitmap, path, AppState.Config?.SaveFormat);
        return path;
    }
}
