using System.IO;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 统一管理本地模型目录：程序安装目录（exe 所在目录）下的 Models 文件夹。
/// 模型跟着程序走，便于整体搬运/备份/删除；与用户配置目录（%APPDATA%）分离。
/// </summary>
public static class ModelLocator
{
    public static string GetModelsDirectory()
    {
        // AppContext.BaseDirectory = exe 所在目录，部署后即为安装目录
        var installDir = AppContext.BaseDirectory;
        var dir = Path.Combine(installDir, "Models");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetOcrModelsDirectory()
    {
        var dir = Path.Combine(GetModelsDirectory(), "OCR");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
