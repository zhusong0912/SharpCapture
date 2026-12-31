using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;

namespace SharpCapture.Views.Settings;

public partial class GeneralPage : SettingsPageBase
{
    private bool _loading;
    private readonly Geometry? _icon;

    public GeneralPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoGear");
        RegisterAnchor("tray", RowTray);
        RegisterAnchor("auto-start", RowAutoStart);
        RegisterAnchor("topmost", RowTopmost);
        RegisterAnchor("pin-opacity", RowOpacity);
        RegisterAnchor("pin-click-through", RowPinClickThrough);
        RegisterAnchor("capture-output", CardCapture);
        RegisterAnchor("version", CardVersion);
    }

    private string? SelectedTag(System.Windows.Controls.ComboBox combo)
        => (combo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string;

    private static void SelectTag(System.Windows.Controls.ComboBox combo, string? tag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is System.Windows.Controls.ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    public override string Key => "general";
    public override string Title => "常规";
    public override string Group => "基础";
    public override Geometry? Icon => _icon;
    public override int Order => 1;

    public override void Load(AppConfig config)
    {
        _loading = true;
        ChkTray.IsChecked = config.ShowTrayIcon;
        var autoStart = AutoStartService.IsEnabled();
        config.AutoStart = autoStart;
        ChkAutoStart.IsChecked = autoStart;
        ChkTranslateTopmost.IsChecked = config.TranslateWindowTopmost;
        var opacity = Math.Clamp(config.PinOpacity, 0.1, 1.0);
        SldOpacity.Value = opacity;
        TxtOpacityValue.Text = $"{Math.Round(opacity * 100)}%";
        ChkUsageStats.IsChecked = config.AnonymousStatsEnabled;
        // 截图输出（P0-5、P0-12）与贴图点击穿透（P0-6）
        SelectTag(CmbSaveFormat, CaptureExport.NormalizeFormat(config.SaveFormat));
        TxtJpegQuality.Text = Math.Clamp(config.JpegQuality, 60, 100).ToString();
        SelectTag(CmbDefaultAction, string.IsNullOrWhiteSpace(config.DefaultCaptureAction) ? "None" : config.DefaultCaptureAction);
        ChkAutoSave.IsChecked = config.AutoSaveEnabled;
        TxtAutoSaveDir.Text = config.AutoSaveDir ?? string.Empty;
        TxtNameTemplate.Text = string.IsNullOrWhiteSpace(config.NameTemplate) ? "{yyyyMMdd_HHmmss}_{w}x{h}" : config.NameTemplate;
        ChkPinClickThrough.IsChecked = config.PinClickThrough;
        _loading = false;

        TxtVersion.Text = $"当前版本：{AppInfo.VersionText}";
        TxtBuild.Text = $"四段版本号：{AppInfo.Version}  ·  .NET {Environment.Version}";
    }

    public override void Save(AppConfig config)
    {
        config.ShowTrayIcon = ChkTray.IsChecked == true;
        config.TranslateWindowTopmost = ChkTranslateTopmost.IsChecked == true;
        config.PinOpacity = Math.Round(SldOpacity.Value, 2);
        config.AnonymousStatsEnabled = ChkUsageStats.IsChecked == true;
        // 截图输出与贴图穿透
        config.SaveFormat = SelectedTag(CmbSaveFormat) ?? "png";
        if (int.TryParse(TxtJpegQuality.Text.Trim(), out var jq))
            config.JpegQuality = Math.Clamp(jq, 60, 100);
        config.DefaultCaptureAction = SelectedTag(CmbDefaultAction) ?? "None";
        config.AutoSaveEnabled = ChkAutoSave.IsChecked == true;
        config.AutoSaveDir = TxtAutoSaveDir.Text.Trim();
        var tpl = TxtNameTemplate.Text.Trim();
        config.NameTemplate = tpl.Length == 0 ? "{yyyyMMdd_HHmmss}_{w}x{h}" : tpl;
        config.PinClickThrough = ChkPinClickThrough.IsChecked == true;

        var wantAutoStart = ChkAutoStart.IsChecked == true;
        if (!AutoStartService.SetEnabled(wantAutoStart, out var error))
        {
            wantAutoStart = AutoStartService.IsEnabled();
            ChkAutoStart.IsChecked = wantAutoStart;
            System.Windows.MessageBox.Show(Ctx.Host, "设置开机自动启动失败：" + error, AppInfo.DisplayName,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        config.AutoStart = wantAutoStart;
    }

    public override void ResetToDefault()
    {
        var d = AppConfig.CreateDefault();
        _loading = true;
        ChkTray.IsChecked = d.ShowTrayIcon;
        ChkAutoStart.IsChecked = d.AutoStart;
        ChkTranslateTopmost.IsChecked = d.TranslateWindowTopmost;
        SldOpacity.Value = d.PinOpacity;
        TxtOpacityValue.Text = $"{Math.Round(d.PinOpacity * 100)}%";
        ChkUsageStats.IsChecked = d.AnonymousStatsEnabled;
        SelectTag(CmbSaveFormat, d.SaveFormat);
        TxtJpegQuality.Text = d.JpegQuality.ToString();
        SelectTag(CmbDefaultAction, d.DefaultCaptureAction);
        ChkAutoSave.IsChecked = d.AutoSaveEnabled;
        TxtAutoSaveDir.Text = d.AutoSaveDir;
        TxtNameTemplate.Text = d.NameTemplate;
        ChkPinClickThrough.IsChecked = d.PinClickThrough;
        _loading = false;
    }

    private void BrowseAutoSaveDir_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择截图自动保存目录",
                SelectedPath = string.IsNullOrWhiteSpace(TxtAutoSaveDir.Text) ? string.Empty : TxtAutoSaveDir.Text
            };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                TxtAutoSaveDir.Text = dlg.SelectedPath;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "选择目录失败：" + ex.Message, AppInfo.DisplayName,
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private void SldOpacity_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || TxtOpacityValue == null) return;
        TxtOpacityValue.Text = $"{Math.Round(e.NewValue * 100)}%";
    }

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "启动与托盘", "显示系统托盘图标", "在任务栏右下角显示或隐藏锐截图标", "tray", "托盘", "图标", "tray");
        yield return Entry(Key, "启动与托盘", "开机自动启动", "登录 Windows 后自动在后台启动", "auto-start", "自启", "开机启动", "启动");
        yield return Entry(Key, "翻译窗口", "翻译窗口置顶显示", "翻译窗口是否始终在最前", "topmost", "置顶", "最前");
        yield return Entry(Key, "贴图", "贴图默认透明度", "新贴图的默认不透明度百分比", "pin-opacity", "透明度", "贴图", "opacity");
        yield return Entry(Key, "贴图", "贴图默认点击穿透", "贴图不拦截鼠标点击，按住 Ctrl 临时恢复交互", "pin-click-through", "穿透", "点击穿透", "Ctrl");
        yield return Entry(Key, "截图输出", "保存格式（PNG / JPG / BMP）", "设置另存为截图与长截图的图片格式", "capture-output", "保存格式", "JPG", "PNG", "BMP", "格式");
        yield return Entry(Key, "截图输出", "JPG 质量", "JPG 保存质量（60-100）", "capture-output", "JPG", "质量", "压缩");
        yield return Entry(Key, "截图输出", "截图默认动作", "按 Enter / 双击确认截图时执行的动作", "capture-output", "默认动作", "复制", "保存", "贴图", "翻译", "识别");
        yield return Entry(Key, "截图输出", "自动保存目录与文件名模板", "保存时直接按模板写入目录，不弹另存为", "capture-output", "自动保存", "目录", "模板", "文件名");
        yield return Entry(Key, "版本信息", "版本信息", "查看当前版本号与构建信息", "version", "版本", "关于");
    }
}
