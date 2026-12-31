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

    // ===== 截图输出：保存格式 / 默认动作 / 自动保存（P0-5、P0-12）=====

    /// <summary>截图保存格式：png（默认）/ jpg / bmp；旧配置没有该字段时为 png</summary>
    public string SaveFormat { get; set; } = "png";

    /// <summary>JPG 保存质量（60～100）</summary>
    public int JpegQuality { get; set; } = 90;

    /// <summary>截图确认（Enter / 双击）时的默认动作：None（复制到剪贴板）/ Copy / Save / Pin / Translate / Ocr</summary>
    public string DefaultCaptureAction { get; set; } = "None";

    /// <summary>开启后「默认动作=保存」时不再弹另存为，直接保存到 AutoSaveDir</summary>
    public bool AutoSaveEnabled { get; set; }

    /// <summary>自动保存目录；为空时使用「图片\SharpCapture」</summary>
    public string AutoSaveDir { get; set; } = string.Empty;

    /// <summary>自动保存文件名模板，支持 {yyyyMMdd_HHmmss}、{yyyyMMdd}、{HHmmss}、{w}、{h}</summary>
    public string NameTemplate { get; set; } = "{yyyyMMdd_HHmmss}_{w}x{h}";

    // ===== 历史与收藏（P0-1、P0-4）=====

    /// <summary>是否保存翻译 / OCR 历史（含收藏），关闭后不再新增记录</summary>
    public bool SaveHistory { get; set; } = true;

    /// <summary>翻译 / OCR 历史上限，超出自动淘汰最旧的未收藏记录</summary>
    public int HistoryMaxCount { get; set; } = 200;

    /// <summary>是否保存最近截图（文件 + 元数据），供复制 / 重贴 / 重识别</summary>
    public bool SaveCaptureHistory { get; set; } = true;

    /// <summary>最近截图保留张数上限</summary>
    public int CaptureHistoryMaxCount { get; set; } = 50;

    // ===== 固定区域截图（P0-3）=====

    /// <summary>用户保存的固定截图区域（整屏物理坐标 + 名称 + 保存时的屏幕信息）</summary>
    public List<CaptureRegionPreset> CaptureRegions { get; set; } = new();

    // ===== 贴图增强（P0-6）=====

    /// <summary>贴图默认点击穿透（按住 Ctrl 临时恢复交互）；关闭则贴图默认可交互</summary>
    public bool PinClickThrough { get; set; }

    /// <summary>最近一次贴图窗口位置（DIP），新建贴图无原截屏位置时用于恢复</summary>
    public double? PinLastLeft { get; set; }
    public double? PinLastTop { get; set; }

    // ===== 系统集成（P0-8）=====

    /// <summary>是否注册 sharpcapture:// URL 协议（当前用户 HKCU，无需管理员）</summary>
    public bool RegisterUrlProtocol { get; set; }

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
