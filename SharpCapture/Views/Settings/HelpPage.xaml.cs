using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;

namespace SharpCapture.Views.Settings;

public partial class HelpPage : SettingsPageBase
{
    public HelpPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoInfo");
        RegisterAnchor("quick-start", SecQuickStart);
        RegisterAnchor("screenshot", SecScreenshot);
        RegisterAnchor("scroll-capture", SecScroll);
        RegisterAnchor("pin", SecPin);
        RegisterAnchor("ocr", SecOcr);
        RegisterAnchor("translate-help", SecTranslate);
        RegisterAnchor("models", SecModels);
        RegisterAnchor("online-network", SecOnline);
        RegisterAnchor("hotkeys-help", SecHotkey);
        RegisterAnchor("faq", SecFaq);
        RegisterAnchor("troubleshooting", SecTrouble);
        RegisterAnchor("release-update", SecRelease);
    }

    private readonly Geometry? _icon;
    public override string Key => "help";
    public override string Title => "帮助与使用说明";
    public override string Group => "系统";
    public override Geometry? Icon => _icon;
    public override int Order => 8;
    public override bool IsReadOnly => true;

    // 帮助页只读：Save / ResetToDefault / Validate 均不写配置
    public override void Load(AppConfig config) { }
    public override void Save(AppConfig config) { }
    public override void ResetToDefault() { }

    public override bool TryOpenAnchor(string? anchor)
    {
        var mapped = anchor switch
        {
            "translate" => "translate-help",
            "hotkeys" => "hotkeys-help",
            "about" => "release-update",
            "model" => "models",
            _ => anchor
        };
        if (string.IsNullOrWhiteSpace(mapped)) return true;
        return base.TryOpenAnchor(mapped);
    }

    private void Toc_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string anchor)
            TryOpenAnchor(anchor);
    }

    private void GoNetwork_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("advanced", "network");
    private void GoAbout_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("about", null);

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "使用说明", "快速上手（默认热键与基本流程）", "启动托盘、默认热键 Alt+X/W/S/E/Q 与截图基本流程", "quick-start", "教程", "怎么用", "上手", "默认热键");
        yield return Entry(Key, "使用说明", "截图与标注工具说明", "各标注工具、快捷键、锚点编辑与删除、智能元素选择、序号拖动", "screenshot", "标注", "箭头", "马赛克", "快捷键", "UI元素", "智能选择", "滚轮", "Shift", "Alt", "序号", "拖动", "移动");
        yield return Entry(Key, "使用说明", "滚动长截图使用说明", "手动滚轮、左键结束、Esc 取消与缩略图预览", "scroll-capture", "长截图", "滚动截图");
        yield return Entry(Key, "使用说明", "贴图使用说明", "贴图拖动、缩放、透明度与右键菜单、文字标注（荧光笔/下划线/删除线）与标注选色", "pin", "贴图", "文字标注", "荧光笔", "波浪线", "直线", "删除线", "颜色", "选色");
        yield return Entry(Key, "使用说明", "文字识别（OCR）说明", "内置英文识别器与中文模型区别、识别语言、高精度模型按需下载与切换", "ocr", "OCR", "中文识别", "石膏板", "识别不准", "切换模型");
        yield return Entry(Key, "使用说明", "翻译与朗读说明", "各翻译引擎对比、并行翻译、语音朗读与历史记录说明", "translate-help", "朗读", "翻译引擎对比", "语音", "历史", "历史记录", "收藏");
        yield return Entry(Key, "使用说明", "本地模型格式与下载渠道说明", "GGUF Instruct 格式、推荐 Qwen2.5、下载渠道与导入", "models", "GGUF", "模型下载", "HuggingFace", "魔搭", "格式");
        yield return Entry(Key, "使用说明", "在线引擎数据去向与网络说明", "代理与超时设置位置、文本发送到第三方服务的提示", "online-network", "隐私", "代理", "超时");
        yield return Entry(Key, "使用说明", "热键改绑方法与冲突处理", "默认热键表、改绑步骤与热键被占用处理", "hotkeys-help", "热键冲突", "改键");
        yield return Entry(Key, "使用说明", "常见问题 FAQ", "划词取不到字、中文识别不出、下载失败、版本不变等", "faq", "FAQ", "问题", "失败", "没反应");
        yield return Entry(Key, "使用说明", "故障排查与 error.log", "日志位置、自动轮转、config.json.bak 备份说明", "troubleshooting", "error.log", "日志", "排查");
        yield return Entry(Key, "使用说明", "版本与更新机制说明", "后台检查更新、托盘气泡与下载源说明", "release-update", "更新", "镜像", "下载源");
    }
}
