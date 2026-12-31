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
    /// <summary>便携模式标记文件名：程序目录存在该文件时，配置/历史/截图缓存都写到程序目录</summary>
    public const string PortableFlagName = "portable.flag";

    /// <summary>是否处于便携模式（程序目录存在 portable.flag，适合放在 U 盘/免安装目录）</summary>
    public static bool IsPortable =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, PortableFlagName));

    /// <summary>数据目录：便携模式=程序目录；否则 %APPDATA%\SharpCapture（配置/历史/截图缓存共用）</summary>
    public static string GetDataDirectory()
    {
        if (IsPortable) return AppContext.BaseDirectory;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SharpCapture");
    }

    private static string ConfigPath => Path.Combine(GetDataDirectory(), "config.json");

    /// <summary>切换便携模式：在程序目录创建/删除 portable.flag；目录不可写时返回 false</summary>
    public static bool SetPortableMode(bool enabled)
    {
        var flag = Path.Combine(AppContext.BaseDirectory, PortableFlagName);
        try
        {
            if (enabled)
                File.WriteAllText(flag, "SharpCapture portable mode");
            else if (File.Exists(flag))
                File.Delete(flag);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 并发保存串行化（设置窗保存与翻译窗关闭写位置可能同时发生）
    private static readonly object SaveLock = new();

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
            if (config == null)
            {
                var defaultConfig = AppConfig.CreateDefault();
                Save(defaultConfig);
                return defaultConfig;
            }
            // JSON 里 "Hotkeys": null 时反序列化不会使用属性默认值，这里补回避免后续 NRE
            config.Hotkeys ??= new();
            // System.Text.Json 反序列化 Dictionary 会新建默认（大小写敏感）比较器，初始化时的
            // OrdinalIgnoreCase 会失效；重建为大小写不敏感，避免引擎开关查询受 id 大小写影响
            var engineEnabled = config.EngineEnabled ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (!ReferenceEquals(engineEnabled.Comparer, StringComparer.OrdinalIgnoreCase))
                engineEnabled = new Dictionary<string, bool>(engineEnabled, StringComparer.OrdinalIgnoreCase);
            config.EngineEnabled = engineEnabled;
            if (config.Hotkeys.Count == 0)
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
            // 配置损坏时回退到默认，保证软件能启动；先把损坏文件备份一份，便于事后恢复/排查
            BackupCorruptedConfig();
            var defaultConfig = AppConfig.CreateDefault();
            Save(defaultConfig);
            return defaultConfig;
        }
    }

    /// <summary>保存配置（原子写：先写临时文件再替换，避免写一半崩溃/断电导致配置损坏）</summary>
    public static void Save(AppConfig config)
    {
        lock (SaveLock)
        {
            Directory.CreateDirectory(GetDataDirectory());
            var json = JsonSerializer.Serialize(config, JsonOptions);
            var tmpPath = ConfigPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            // File.Move(overwrite:true) 原子替换目标文件
            File.Move(tmpPath, ConfigPath, overwrite: true);
        }
    }

    /// <summary>把损坏/无法解析的原配置备份为 config.json.bak（备份失败忽略，不影响启动）</summary>
    private static void BackupCorruptedConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            File.Copy(ConfigPath, ConfigPath + ".bak", overwrite: true);
        }
        catch { /* 备份失败不阻断启动 */ }
    }

    /// <summary>获取配置文件路径（供设置面板显示）</summary>
    public static string GetConfigPath() => ConfigPath;
}
