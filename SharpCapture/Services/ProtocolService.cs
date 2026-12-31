using Microsoft.Win32;

namespace SharpCapture.Services;

/// <summary>
/// URL 协议注册（P0-8）：sharpcapture:// —— 当前用户 HKCU，无需管理员权限。
/// 协议命令把完整 URL 作为参数传给程序，由 <see cref="ParseAction"/> 解析成动作。
/// </summary>
public static class ProtocolService
{
    public const string Scheme = "sharpcapture";
    private const string RootKey = @"Software\Classes\sharpcapture";

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RootKey);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>注册 / 取消注册协议；失败返回 false（不影响其他功能）</summary>
    public static bool SetRegistered(bool enabled, string? exePath = null)
    {
        try
        {
            if (enabled)
            {
                var exe = exePath;
                if (string.IsNullOrWhiteSpace(exe) || !System.IO.File.Exists(exe))
                    exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                        ?? System.IO.Path.Combine(AppContext.BaseDirectory, "SharpCapture.exe");
                using var key = Registry.CurrentUser.CreateSubKey(RootKey);
                if (key == null) return false;
                key.SetValue(string.Empty, "URL:SharpCapture Protocol");
                key.SetValue("URL Protocol", string.Empty);
                using (var icon = key.CreateSubKey("DefaultIcon"))
                    icon?.SetValue(string.Empty, $"\"{exe}\",0");
                using var command = key.CreateSubKey(@"shell\open\command");
                command?.SetValue(string.Empty, $"\"{exe}\" \"%1\"");
                return true;
            }

            Registry.CurrentUser.DeleteSubKeyTree(RootKey, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把启动参数解析成动作：capture / copy / save / pin / ocr / translate / scroll / settings</summary>
    public static bool TryParseArgument(string arg, out string action)
    {
        action = string.Empty;
        if (string.IsNullOrWhiteSpace(arg)) return false;
        var text = arg.Trim();
        if (text.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
            text = text[(Scheme.Length + 3)..];
        else if (text.StartsWith("--", StringComparison.Ordinal))
            text = text[2..];
        else
            return false;

        // 去查询串、路径分隔符与多余斜杠
        var cut = text.IndexOfAny(new[] { '?', '#', '/' });
        if (cut >= 0) text = text[..cut];
        action = text.Trim().ToLowerInvariant() switch
        {
            "capture" or "screenshot" => "capture",
            "copy" => "copy",
            "save" => "save",
            "pin" => "pin",
            "ocr" => "ocr",
            "translate" => "translate",
            "scroll" => "scroll",
            "settings" => "settings",
            "show" or "main" or "" => "show",
            _ => string.Empty
        };
        return action.Length > 0;
    }
}
