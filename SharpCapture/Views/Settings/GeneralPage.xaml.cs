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
        RegisterAnchor("usage-stats", RowUsageStats);
        RegisterAnchor("version", CardVersion);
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
        _loading = false;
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
        yield return Entry(Key, "匿名使用统计", "发送匿名启动计数", "仅上报随机编号与版本号，不收集任何内容", "usage-stats", "统计", "隐私", "匿名");
        yield return Entry(Key, "版本信息", "版本信息", "查看当前版本号与构建信息", "version", "版本", "关于");
    }
}
