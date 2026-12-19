using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace SharpCapture.Services;

/// <summary>
/// 开机自动启动：读写当前用户注册表 Run 项（HKCU\Software\Microsoft\Windows\CurrentVersion\Run），
/// 不需要管理员权限。程序本身无参数启动即为隐藏主窗口、常驻托盘，所以这里只写 exe 路径即可。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SharpCapture";

    /// <summary>获取当前运行的可执行文件路径（用于写入启动项）</summary>
    public static string ExecutablePath
    {
        get
        {
            // 正常发布/调试运行：Environment.ProcessPath 即 SharpCapture.exe
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath) &&
                processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }

            // 兜底：通过 dotnet SharpCapture.dll 方式启动时，进程路径是 dotnet.exe，
            // 此时用程序集所在目录下的同名 apphost（SharpCapture.exe）。
            var asmPath = Assembly.GetExecutingAssembly().Location;
            var exePath = Path.ChangeExtension(asmPath, ".exe");
            return File.Exists(exePath) ? exePath : asmPath;
        }
    }

    /// <summary>当前是否已开启开机自启（以注册表为准，且路径仍然有效）</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(value)) return false;

            var path = ExtractPath(value);
            return path.Length > 0 && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 开启或关闭开机自启。成功返回 true；失败返回 false 并给出原因（error 为 null 表示无错误）。
    /// </summary>
    public static bool SetEnabled(bool enabled, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null)
            {
                error = "无法打开当前用户的启动项注册表。";
                return false;
            }

            if (enabled)
            {
                var exePath = ExecutablePath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    error = "找不到程序可执行文件，无法设置开机自启。";
                    return false;
                }
                key.SetValue(ValueName, $"\"{exePath}\"", RegistryValueKind.String);
            }
            else
            {
                // 不存在时 DeleteValue 不抛出（throwOnMissingValue: false）
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>从注册表命令行中取出可执行文件路径（去掉两侧引号；无引号时截到第一个空格前的 .exe）</summary>
    private static string ExtractPath(string commandLine)
    {
        var s = commandLine.Trim();
        if (s.Length == 0) return string.Empty;
        if (s[0] == '"')
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : s.Trim('"');
        }
        var exeIndex = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeIndex > 0 ? s.Substring(0, exeIndex + 4) : s;
    }
}
