using System.IO;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 配置持久化服务：JSON 文件存到 %APPDATA%\SharpCapture\config.json
/// 用 System.Text.Json，配置改动后即时生效由调用方重新读取实现。
/// </summary>
public static class ConfigService
{
    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SharpCapture");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>读取配置，文件不存在则创建默认配置并落盘</summary>
    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                var defaultConfig = AppConfig.CreateDefault();
                Save(defaultConfig);
                return defaultConfig;
            }
            var json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (config == null || config.Hotkeys.Count == 0)
            {
                var defaultConfig = AppConfig.CreateDefault();
                Save(defaultConfig);
                return defaultConfig;
            }
            // 版本升级补齐新增热键（例如旧配置没有单独的「截图」热键）：缺哪个补默认值
            var defaults = AppConfig.CreateDefault().Hotkeys;
            var added = false;
            foreach (var d in defaults)
            {
                if (config.Hotkeys.All(h => h.Action != d.Action))
                {
                    config.Hotkeys.Add(new HotkeyConfig(d.Action, d.Modifiers, d.Key, d.Display));
                    added = true;
                }
            }
            // 历史版本用 Alt 组合键时误把 Key.System 当成主键，存成了 Key=0 / "Alt+System"，
            // 这类热键注册时被跳过（等于没设置）。启动时自动清洗，用户重新绑定即可。
            var cleaned = false;
            foreach (var h in config.Hotkeys)
            {
                if (h.Key == 0 || h.Display?.Contains("System") == true)
                {
                    if (h.Display != "未设置") { h.Display = "未设置"; cleaned = true; }
                    h.Modifiers = 0;
                    h.Key = 0;
                }
            }
            if (added || cleaned) Save(config);
            return config;
        }
        catch (Exception)
        {
            // 配置损坏时回退到默认，保证软件能启动
            var defaultConfig = AppConfig.CreateDefault();
            Save(defaultConfig);
            return defaultConfig;
        }
    }

    /// <summary>保存配置</summary>
    public static void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigPath, json);
    }

    /// <summary>获取配置文件路径（供设置面板显示）</summary>
    public static string GetConfigPath() => ConfigPath;
}
