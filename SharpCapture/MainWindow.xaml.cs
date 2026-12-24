using System.Windows;
using SharpCapture.Services;

namespace SharpCapture;

/// <summary>
/// 主窗口：阶段 01 只做状态展示和触发入口。
/// 截图统一走 App 协调（热键 / 托盘 / 主窗按钮共用一套标注工具栏流程）。
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        TxtSubtitle.Text = $"截图 · 贴图 · 翻译  ·  版本 {AppInfo.VersionText}";
        // 关闭主窗只是隐藏到托盘，不退出程序（退出只有托盘右键「退出」）
        Closing += (_, e) =>
        {
            e.Cancel = true;
            Hide();
        };
    }

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        (System.Windows.Application.Current as App)?.StartCapture();
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        (System.Windows.Application.Current as App)?.OpenSettingsPage("help", "quick-start");
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        (System.Windows.Application.Current as App)?.OpenSettingsPage("general");
    }
}
