using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views.Settings;

public partial class AdvancedPage : SettingsPageBase
{
    private readonly Geometry? _icon;

    public AdvancedPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoGear");
        RegisterAnchor("storage", CardStorage);
        RegisterAnchor("network", CardNetwork);
        RegisterAnchor("regions", CardRegions);
        RegisterAnchor("capture-history", CardCaptureHistory);
        RegisterAnchor("portable", CardPortable);
        RegisterAnchor("diagnostics", CardDiag);
    }

    public override string Key => "advanced";
    public override string Title => "高级与诊断";
    public override string Group => "系统";
    public override Geometry? Icon => _icon;
    public override int Order => 7;

    public override void Load(AppConfig config)
    {
        TxtConfigPath.Text = ConfigService.GetConfigPath();
        TxtModelsDir.Text = ModelLocator.GetModelsDirectory();
        TxtOcrDir.Text = OcrModelDownloadService.GetModelDirectory();
        config.Online ??= new OnlineTranslateConfig();
        ChkUseSystemProxy.IsChecked = config.Online.UseSystemProxy;
        TxtTimeoutSeconds.Text = config.Online.TimeoutSeconds.ToString();
        TxtNetError.Visibility = Visibility.Collapsed;
        // 固定区域（P0-3）
        RegionsList.ItemsSource = null;
        RegionsList.ItemsSource = config.CaptureRegions.ToList();
        // 最近截图（P0-4）
        ChkSaveCaptureHistory.IsChecked = config.SaveCaptureHistory;
        TxtCaptureHistoryMax.Text = Math.Clamp(config.CaptureHistoryMaxCount, 5, 500).ToString();
        // 便携模式与 URL 协议（P0-8、P0-9）
        var portable = ConfigService.IsPortable;
        TxtPortableStatus.Text = portable ? "已启用（配置/历史写在程序目录）" : "未启用（配置写在 %APPDATA%\\SharpCapture）";
        BtnPortable.Content = portable ? "取消便携模式" : "启用便携模式";
        ChkUrlProtocol.IsChecked = config.RegisterUrlProtocol;
    }

    public override void Save(AppConfig config)
    {
        config.Online ??= new OnlineTranslateConfig();
        config.Online.UseSystemProxy = ChkUseSystemProxy.IsChecked == true;
        if (int.TryParse(TxtTimeoutSeconds.Text.Trim(), out var t))
            config.Online.TimeoutSeconds = Math.Clamp(t, 5, 120);
        config.SaveCaptureHistory = ChkSaveCaptureHistory.IsChecked == true;
        if (int.TryParse(TxtCaptureHistoryMax.Text.Trim(), out var cmax))
            config.CaptureHistoryMaxCount = Math.Clamp(cmax, 5, 500);
        config.RegisterUrlProtocol = ChkUrlProtocol.IsChecked == true;
    }

    public override bool Validate(out string? error, out string? anchor)
    {
        error = null;
        anchor = null;
        if (!int.TryParse(TxtTimeoutSeconds.Text.Trim(), out var t) || t < 5 || t > 120)
        {
            error = "请求超时请输入 5～120 之间的整数秒数。";
            anchor = "network";
            TxtNetError.Text = error;
            TxtNetError.Visibility = Visibility.Visible;
            return false;
        }
        TxtNetError.Visibility = Visibility.Collapsed;
        return true;
    }

    public override void ResetToDefault()
    {
        var d = new OnlineTranslateConfig();
        ChkUseSystemProxy.IsChecked = d.UseSystemProxy;
        TxtTimeoutSeconds.Text = d.TimeoutSeconds.ToString();
        TxtNetError.Visibility = Visibility.Collapsed;
        var defaults = AppConfig.CreateDefault();
        ChkSaveCaptureHistory.IsChecked = defaults.SaveCaptureHistory;
        TxtCaptureHistoryMax.Text = defaults.CaptureHistoryMaxCount.ToString();
        ChkUrlProtocol.IsChecked = defaults.RegisterUrlProtocol;
    }

    // ==================== 固定区域（P0-3） ====================

    private void DeleteRegion_Click(object sender, RoutedEventArgs e)
    {
        if (RegionsList.SelectedItem is not CaptureRegionPreset preset) return;
        Ctx.Config.CaptureRegions.RemoveAll(p => p.Id == preset.Id);
        Ctx.PersistNow();
        RegionsList.ItemsSource = null;
        RegionsList.ItemsSource = Ctx.Config.CaptureRegions.ToList();
    }

    private void ClearRegions_Click(object sender, RoutedEventArgs e)
    {
        if (Ctx.Config.CaptureRegions.Count == 0) return;
        var answer = System.Windows.MessageBox.Show(Ctx.Host, "确定清空全部固定区域吗？", "固定区域截图",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        Ctx.Config.CaptureRegions.Clear();
        Ctx.PersistNow();
        RegionsList.ItemsSource = null;
        RegionsList.ItemsSource = Ctx.Config.CaptureRegions.ToList();
    }

    // ==================== 最近截图（P0-4） ====================

    private void OpenCaptureHistory_Click(object sender, RoutedEventArgs e)
        => OpenFolder(CaptureHistoryService.GetHistoryDirectory());

    private void ClearCaptureHistory_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(Ctx.Host, "确定清空最近截图历史吗？已保存的图片文件会被删除。", "最近截图",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        CaptureHistoryService.Clear();
    }

    // ==================== 便携模式（P0-9） ====================

    private void TogglePortable_Click(object sender, RoutedEventArgs e)
    {
        var enable = !ConfigService.IsPortable;
        var msg = enable
            ? "启用便携模式后，配置、历史和截图缓存将写在程序目录（portable.flag），需要重启锐截才能生效。\n\n确定启用吗？"
            : "取消便携模式后，配置将回到 %APPDATA%\\SharpCapture（程序目录里的配置不会自动迁移），需要重启锐截才能生效。\n\n确定取消吗？";
        var answer = System.Windows.MessageBox.Show(Ctx.Host, msg, "便携模式",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        if (!ConfigService.SetPortableMode(enable))
        {
            System.Windows.MessageBox.Show(Ctx.Host,
                "切换便携模式失败：程序目录不可写。请把锐截放到可写目录（如 U 盘或桌面文件夹）后再试。",
                "便携模式", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var nowPortable = ConfigService.IsPortable;
        TxtPortableStatus.Text = nowPortable ? "已启用（配置/历史写在程序目录）" : "未启用（配置写在 %APPDATA%\\SharpCapture）";
        BtnPortable.Content = nowPortable ? "取消便携模式" : "启用便携模式";
        System.Windows.MessageBox.Show(Ctx.Host, "已切换，重启锐截后生效。", "便携模式",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        string dir = tag switch
        {
            "gguf" => ModelLocator.GetModelsDirectory(),
            "ocr" => OcrModelDownloadService.GetModelDirectory(),
            _ => Path.GetDirectoryName(ConfigService.GetConfigPath()) ?? ConfigService.GetConfigPath()
        };
        OpenFolder(dir);
    }

    private void OpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SharpCapture");
        Directory.CreateDirectory(dir);
        OpenFolder(dir);
    }

    private void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "打开目录失败：" + ex.Message, "高级与诊断",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(Ctx.Host,
            "确定要把所有设置（含热键、语言、引擎开关、网络与自启）恢复为出厂默认吗？\n\n模型文件、日志和已下载的安装包不会被删除。",
            "重置所有设置", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var current = Ctx.Config;
        var d = AppConfig.CreateDefault();
        // 原地覆盖现有 _config 属性，保持与 App 共享同一个对象引用
        current.ShowTrayIcon = d.ShowTrayIcon;
        current.AutoStart = d.AutoStart;
        current.TranslateWindowTopmost = d.TranslateWindowTopmost;
        current.PinOpacity = d.PinOpacity;
        current.SourceLanguage = d.SourceLanguage;
        current.TargetLanguage = d.TargetLanguage;
        current.SpeechRate = d.SpeechRate;
        current.AnnotationThickness = d.AnnotationThickness;
        current.UpdateDownloadSource = d.UpdateDownloadSource;
        current.TranslateEngine = d.TranslateEngine;
        current.OcrLanguage = d.OcrLanguage;
        current.OcrRecModel = d.OcrRecModel;
        current.Hotkeys = d.Hotkeys.Select(h => new HotkeyConfig(h.Action, h.Modifiers, h.Key, h.Display)).ToList();
        current.EngineEnabled = new Dictionary<string, bool>(d.EngineEnabled, StringComparer.OrdinalIgnoreCase);
        current.Online = new OnlineTranslateConfig();
        current.Translate.ThreadCount = d.Translate.ThreadCount;
        current.Translate.ContextSize = d.Translate.ContextSize;
        current.Translate.GpuLayerCount = d.Translate.GpuLayerCount;
        AutoStartService.SetEnabled(false, out _);

        Ctx.ReloadAllPages();
        Ctx.PersistNow();
    }

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "存储与目录", "配置文件位置", "config.json 所在路径，可一键打开目录", "storage", "配置", "config", "路径", "文件位置");
        yield return Entry(Key, "存储与目录", "模型存放目录", "打开翻译 GGUF 模型或 OCR 模型所在文件夹", "storage", "模型目录", "Models", "路径");
        yield return Entry(Key, "网络", "跟随系统代理", "在线翻译引擎是否使用系统代理", "network", "代理", "proxy", "网络");
        yield return Entry(Key, "网络", "请求超时时间", "在线引擎超时秒数（5-120 秒）", "network", "超时", "timeout", "网络");
        yield return Entry(Key, "固定区域截图", "固定区域管理与一键截取", "截图时按 P 保存固定区域，托盘一键重新截取；此处可删除", "regions", "固定区域", "预设", "区域");
        yield return Entry(Key, "最近截图", "最近截图历史", "保存最近 N 张截图，支持重新复制/贴图/识别文字", "capture-history", "最近截图", "截图历史", "缓存");
        yield return Entry(Key, "便携模式与系统集成", "便携模式", "配置与数据随程序目录存放（portable.flag）", "portable", "便携", "U盘", "portable");
        yield return Entry(Key, "便携模式与系统集成", "注册 sharpcapture:// URL 协议", "让浏览器或脚本链接直接触发截图/翻译/识别", "portable", "协议", "URL", "sharpcapture", "命令行");
        yield return Entry(Key, "诊断与重置", "日志目录（error.log）", "打开日志文件夹查看崩溃与异常记录", "diagnostics", "日志", "log", "报错", "排查");
        yield return Entry(Key, "诊断与重置", "重置所有设置", "将全部配置恢复为默认值（二次确认）", "diagnostics", "重置", "恢复出厂", "默认");
    }
}
