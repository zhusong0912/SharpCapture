using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using SharpCapture.Models;
using SharpCapture.Services;

namespace SharpCapture.Views.Settings;

public partial class AboutPage : SettingsPageBase
{
    private const string QqGroupNumber = "1131803037";
    private const string QqGroupUrl = "https://qm.qq.com/q/G2KKPefRaU";

    private UpdateInfo? _latestUpdate;
    private CancellationTokenSource? _updateCts;
    private bool _checkingUpdate;
    private bool _updateCheckedOnce;
    private bool _downloadingUpdate;
    private readonly Geometry? _icon;

    public AboutPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoInfo");
        TxtAboutVersion.Text = $"版本 {AppInfo.VersionText}";
        TxtUpdateRepo.Text = $"更新源：Gitee（{AppInfo.GiteeRepoUrl}）优先 / GitHub（{AppInfo.RepoUrl}）备用";
        RegisterAnchor("software-update", CardUpdate);
    }

    public override string Key => "about";
    public override string Title => "关于与更新";
    public override string Group => "系统";
    public override Geometry? Icon => _icon;
    public override int Order => 9;

    public override void Load(AppConfig config)
    {
        var source = string.IsNullOrWhiteSpace(config.UpdateDownloadSource) ? "auto" : config.UpdateDownloadSource;
        if (source is not ("auto" or "gitee" or "github" or "ghproxy" or "ghfast")) source = "auto";
        CmbUpdateSource.SelectedValue = source;
        ChkAutoUpdate.IsChecked = config.AutoUpdateEnabled;
    }

    public override void Save(AppConfig config)
    {
        config.UpdateDownloadSource = CmbUpdateSource.SelectedValue as string ?? "auto";
        config.AutoUpdateEnabled = ChkAutoUpdate.IsChecked == true;
    }

    public override void ResetToDefault()
    {
        var d = AppConfig.CreateDefault();
        CmbUpdateSource.SelectedValue = d.UpdateDownloadSource;
        ChkAutoUpdate.IsChecked = d.AutoUpdateEnabled;
    }

    private void ChkAutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        // 与引擎开关一致：切换即写盘生效，无需等关闭设置窗
        Save(Ctx.Config);
        Ctx.PersistNow();
    }

    public override Task OnNavigatedAsync() => EnsureCheckedOnceAsync();

    public async Task EnsureCheckedOnceAsync()
    {
        if (!_updateCheckedOnce && !_checkingUpdate && !_downloadingUpdate)
            await CheckForUpdatesAsync();
    }

    public override void CancelRunningTasks()
    {
        try { _updateCts?.Cancel(); } catch { /* ignore */ }
    }

    private void SetUpdateStatus(string text, Color color)
    {
        TxtUpdateStatus.Text = text;
        TxtUpdateStatus.Foreground = new SolidColorBrush(color);
    }

    private void BtnOpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.RepoUrl);
    private void BtnOpenReleases_Click(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ReleasesUrl);
    private void BtnOpenGiteeReleases_Click(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.GiteeReleasesUrl);

    private void BtnOpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = !string.IsNullOrWhiteSpace(_latestUpdate?.ReleaseUrl) ? _latestUpdate!.ReleaseUrl : AppInfo.ReleasesUrl;
        OpenUrl(url);
    }

    private void OpenQqGroup_Click(object sender, RoutedEventArgs e) => OpenUrl(QqGroupUrl);

    private void CopyGroupNumber_Click(object sender, RoutedEventArgs e)
    {
        var result = ClipboardHelper.SetText(QqGroupNumber);
        TxtQqGroupHint.Text = result.Success ? "群号已复制" : result.FriendlyMessage;
        TxtQqGroupHint.Foreground = new SolidColorBrush(result.Success
            ? Color.FromRgb(0x1A, 0x9A, 0x5A) : Color.FromRgb(0xC0, 0x50, 0x1A));
    }

    private void OpenHelp_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("help", "quick-start");
    private void OpenUpdateHelp_Click(object sender, RoutedEventArgs e) => Ctx.ShowHelp("release-update");

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "打开链接失败：" + ex.Message, AppInfo.DisplayName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    public async Task CheckForUpdatesAsync()
    {
        if (_checkingUpdate || _downloadingUpdate) return;
        _checkingUpdate = true;
        _updateCheckedOnce = true;
        BtnCheckUpdate.IsEnabled = false;
        UpdateNotesPanel.Visibility = Visibility.Collapsed;
        UpdateDownloadPanel.Visibility = Visibility.Collapsed;
        _latestUpdate = null;
        SetUpdateStatus("正在检查更新…", Color.FromRgb(0x6B, 0x72, 0x7C));

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        try
        {
            var preferred = CmbUpdateSource.SelectedValue as string
                ?? (string.IsNullOrWhiteSpace(Ctx.Config.UpdateDownloadSource) ? "auto" : Ctx.Config.UpdateDownloadSource);
            var result = await UpdateService.CheckForUpdatesAsync(_updateCts.Token, preferred);
            if (!result.Success)
            {
                SetUpdateStatus(result.Message, Color.FromRgb(0xC0, 0x50, 0x1A));
                return;
            }
            if (!result.HasUpdate || result.Latest == null)
            {
                SetUpdateStatus(result.Message, Color.FromRgb(0x1A, 0x9A, 0x5A));
                return;
            }

            _latestUpdate = result.Latest;
            var sourceHint = string.IsNullOrWhiteSpace(_latestUpdate.SourceName) ? "" : $"，来源 {_latestUpdate.SourceName}";
            SetUpdateStatus($"发现新版本 {_latestUpdate.VersionText}（当前 {AppInfo.VersionText}{sourceHint}）",
                Color.FromRgb(0x0A, 0x84, 0xFF));

            TxtUpdateTitle.Text = string.IsNullOrWhiteSpace(_latestUpdate.Title)
                ? $"新版本 {_latestUpdate.VersionText}"
                : $"{_latestUpdate.Title}（{_latestUpdate.VersionText}）";
            var notes = _latestUpdate.ReleaseNotes?.Trim();
            TxtUpdateNotes.Text = string.IsNullOrWhiteSpace(notes) ? "该版本暂无更新说明。" : notes;
            BtnInstallUpdate.Visibility = _latestUpdate.HasInstaller ? Visibility.Visible : Visibility.Collapsed;
            BtnInstallUpdate.IsEnabled = true;
            if (!_latestUpdate.HasInstaller)
                SetUpdateStatus($"发现新版本 {_latestUpdate.VersionText}，未找到安装包，请打开发布页面手动下载",
                    Color.FromRgb(0xC0, 0x50, 0x1A));
            UpdateNotesPanel.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            SetUpdateStatus("已取消检查更新", Color.FromRgb(0x6B, 0x72, 0x7C));
        }
        catch (Exception ex)
        {
            SetUpdateStatus("检查更新失败：" + ex.Message, Color.FromRgb(0xC0, 0x50, 0x1A));
        }
        finally
        {
            _checkingUpdate = false;
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private void BtnUpdateCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _updateCts?.Cancel(); } catch { /* ignore */ }
    }

    private async void BtnInstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate == null || _downloadingUpdate) return;
        if (!_latestUpdate.HasInstaller)
        {
            BtnOpenRelease_Click(sender, e);
            return;
        }

        // 保存下载源偏好再开始下载
        Save(Ctx.Config);
        Ctx.PersistNow();

        _downloadingUpdate = true;
        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.IsEnabled = false;
        BtnOpenRelease.IsEnabled = false;
        UpdateDownloadPanel.Visibility = Visibility.Visible;
        BtnUpdateCancel.Visibility = Visibility.Visible;
        PbUpdate.IsIndeterminate = false;
        PbUpdate.Value = 0;
        TxtUpdateProgress.Text = "准备下载…";
        SetUpdateStatus($"正在下载 {_latestUpdate.VersionText} 安装包…", Color.FromRgb(0x0A, 0x84, 0xFF));

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var launching = false;
        try
        {
            var progress = new Progress<(int percent, string status)>(p =>
            {
                if (p.percent < 0) PbUpdate.IsIndeterminate = true;
                else
                {
                    PbUpdate.IsIndeterminate = false;
                    PbUpdate.Value = Math.Clamp(p.percent, 0, 100);
                }
                TxtUpdateProgress.Text = p.status;
            });

            var info = _latestUpdate;
            var downloadSource = CmbUpdateSource.SelectedValue as string ?? Ctx.Config.UpdateDownloadSource ?? "auto";
            var installerPath = await UpdateService.DownloadInstallerAsync(info, progress, _updateCts.Token, downloadSource);
            PbUpdate.IsIndeterminate = false;
            PbUpdate.Value = 100;
            TxtUpdateProgress.Text = "下载完成";
            SetUpdateStatus($"新版本 {info.VersionText} 已下载完成", Color.FromRgb(0x1A, 0x9A, 0x5A));

            var confirm = System.Windows.MessageBox.Show(Ctx.Host,
                $"新版本 {info.VersionText} 安装包已下载完成。\n\n点击「是」将关闭程序并启动安装，安装完成后会自动重新打开。\n点击「否」暂不安装（安装包已保存在临时目录）。",
                "安装更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                TxtUpdateProgress.Text = "安装包已保存：" + installerPath;
                return;
            }

            launching = true;
            UpdateService.RunInstaller(installerPath);
            System.Windows.Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            PbUpdate.IsIndeterminate = false;
            TxtUpdateProgress.Text = "已取消下载";
            SetUpdateStatus("已取消下载更新", Color.FromRgb(0x6B, 0x72, 0x7C));
        }
        catch (Exception ex)
        {
            PbUpdate.IsIndeterminate = false;
            TxtUpdateProgress.Text = "下载失败：" + ex.Message;
            SetUpdateStatus("下载更新失败：" + ex.Message, Color.FromRgb(0xC0, 0x50, 0x1A));
        }
        finally
        {
            _downloadingUpdate = false;
            if (!launching)
            {
                BtnCheckUpdate.IsEnabled = true;
                BtnInstallUpdate.IsEnabled = true;
                BtnOpenRelease.IsEnabled = true;
                BtnUpdateCancel.Visibility = Visibility.Collapsed;
            }
        }
    }

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "应用信息", "GitHub 仓库与发布页面", "打开开源仓库、查看当前版本与历史发布", null, "仓库", "GitHub", "版本");
        yield return Entry(Key, "交流群", "锐截 SharpCapture 交流群", "QQ 群 1131803037，或点击「加入群聊」按钮直接入群", null, "QQ", "群", "交流", "1131803037", "入群");
        yield return Entry(Key, "软件更新", "自动更新、检查更新与下载源", "自动更新开关（默认开启，自动后台下载安装包），手动检查新版本，选择自动 / Gitee / GitHub / ghproxy / ghfast 下载源", "software-update", "更新", "自动更新", "自动下载", "检查更新", "下载源", "镜像", "Gitee", "GitHub", "ghproxy", "ghfast");
    }
}
