namespace SharpCapture.Models;

/// <summary>
/// 应用配置（%APPDATA%\SharpCapture\config.json）。
/// System.Text.Json 按属性名直接序列化/反序列化，属性名保持与旧版本一致以兼容用户已有配置。
/// </summary>
public sealed class AppConfig
{
    private const uint ModAlt = 0x0001;

    // ===== 常规 =====
    public bool ShowTrayIcon { get; set; } = true;
    public bool AutoStart { get; set; }
    public bool TranslateWindowTopmost { get; set; } = true;
    public double PinOpacity { get; set; } = 0.9;
    public double? TranslateWindowLeft { get; set; }
    public double? TranslateWindowTop { get; set; }
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "zh-CN";
    public int SpeechRate { get; set; }

    /// <summary>标注粗细：记住用户上次选的值，下次截图不再恢复默认</summary>
    public int AnnotationThickness { get; set; } = 3;

    /// <summary>贴图文字标注颜色（#AARRGGBB）：记住上次选的颜色并在新贴图中回填；空字符串 = 使用各标注默认色</summary>
    public string PinMarkupColor { get; set; } = string.Empty;

    /// <summary>更新包下载源：auto（Gitee 优先）/ gitee / github / ghproxy / ghfast</summary>
    public string UpdateDownloadSource { get; set; } = "auto";

    /// <summary>自动更新：启动后自动检查并在发现新版本时后台下载安装包（完成后提示安装）；关闭则仅托盘气泡提醒</summary>
    public bool AutoUpdateEnabled { get; set; } = true;

    /// <summary>是否发送最小化匿名使用统计（仅随机 ID + 版本号，可在设置页关闭）</summary>
    public bool AnonymousStatsEnabled { get; set; } = true;

    /// <summary>匿名安装 ID：首次启动时随机生成，与设备/账号无关，可随时重置</summary>
    public string StatsInstallId { get; set; } = string.Empty;

    /// <summary>最近一次成功上报的日期（yyyy-MM-dd），每天最多上报一次</summary>
    public string StatsLastReportDate { get; set; } = string.Empty;

    // ===== 翻译 =====
    public string TranslateEngine { get; set; } = "QwenGguf";
    public string OcrLanguage { get; set; } = "ch";

    /// <summary>中文 OCR 识别模型偏好：mobile（默认最小模型）/ server（v5 server）/ v6（v6 medium）。
    /// 旧配置文件没有该字段时保持默认值 mobile，随包自带即可用。</summary>
    public string OcrRecModel { get; set; } = "mobile";
    public List<HotkeyConfig> Hotkeys { get; set; } = new();

    /// <summary>各翻译引擎开关；没记录过则默认开启（兼容旧配置）</summary>
    public Dictionary<string, bool> EngineEnabled { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public OnlineTranslateConfig Online { get; set; } = new();
    public TranslateConfig Translate { get; set; } = new();

    public bool IsEngineEnabled(string id) =>
        !EngineEnabled.TryGetValue(id, out var enabled) || enabled;

    /// <summary>默认配置：只绑定 5 个常用热键，其余动作留空由用户在设置里自行绑定</summary>
    public static AppConfig CreateDefault()
    {
        return new AppConfig
        {
            Hotkeys = new List<HotkeyConfig>
            {
                new("Screenshot",          ModAlt, 0x58, "Alt+X"), // X
                new("DelayScreenshot",     0,      0,    "未设置"),
                new("ScreenshotCopy",      0,      0,    "未设置"),
                new("ScreenshotSave",      0,      0,    "未设置"),
                new("ScreenshotPin",       0,      0,    "未设置"),
                new("ScreenshotScroll",    0,      0,    "未设置"),
                new("SilentOcr",           ModAlt, 0x53, "Alt+S"), // S
                new("OcrCopy",             0,      0,    "未设置"),
                new("ScreenshotTranslate", ModAlt, 0x57, "Alt+W"), // W
                new("ChoiceTranslate",     ModAlt, 0x45, "Alt+E"), // E
                new("InputTranslate",      ModAlt, 0x51, "Alt+Q")  // Q
            },
            EngineEnabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Microsoft"] = true,
                ["Bilibili"] = true,
                ["MyMemory"] = true,
                ["Google"] = false, // 国内普遍不可达，默认关闭；可在设置里手动开启
                ["OpenAiCompatible"] = true,
                ["QwenGguf"] = true
            }
        };
    }
}
