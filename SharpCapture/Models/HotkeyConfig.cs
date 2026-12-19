namespace SharpCapture.Models;

/// <summary>
/// 一个全局热键配置。Modifiers 使用 Win32 MOD_* 位标志（ALT=1 / CONTROL=2 / SHIFT=4 / WIN=8），
/// Key 是 Virtual-Key 码；Display 是给用户看的文字，如 "Alt+X"。
/// 需要可写属性：设置窗口改绑热键后直接改同一个实例并落盘。
/// </summary>
public sealed class HotkeyConfig
{
    public string Action { get; set; } = "";
    public uint Modifiers { get; set; }
    public uint Key { get; set; }
    public string Display { get; set; } = "未设置";

    public HotkeyConfig() { }

    public HotkeyConfig(string action, uint modifiers, uint key, string display)
    {
        Action = action;
        Modifiers = modifiers;
        Key = key;
        Display = display;
    }
}
