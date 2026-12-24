using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views.Settings;

public partial class OcrPage : SettingsPageBase
{
    private readonly OcrModelDownloadService _ocrDownloader = new();
    private CancellationTokenSource? _ocrCts;
    private string _loadedLang = "ch";
    private readonly Geometry? _icon;

    public OcrPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoOcr");
        RegisterAnchor("ocr-language", CardOcrLang);
        RegisterAnchor("ocr-model", CardOcrModel);
    }

    public override string Key => "ocr";
    public override string Title => "文字识别（OCR）";
    public override string Group => "文字识别";
    public override Geometry? Icon => _icon;
    public override int Order => 6;

    public bool IsModelReady => _ocrDownloader.IsReady();

    public override void Load(AppConfig config)
    {
        _loadedLang = string.Equals(config.OcrLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ch";
        CmbOcrLanguage.SelectedValue = _loadedLang;
        RefreshOcrStatus();
    }

    public override void Save(AppConfig config)
    {
        var lang = CmbOcrLanguage.SelectedValue as string ?? "ch";
        config.OcrLanguage = lang;
        if (!string.Equals(lang, _loadedLang, StringComparison.OrdinalIgnoreCase))
        {
            _loadedLang = lang;
            // 语言偏好改变后释放旧 OCR 工作流，下次识别按新语言加载
            Ctx.SetModelChanged(true);
        }
    }

    public override void ResetToDefault()
    {
        CmbOcrLanguage.SelectedValue = AppConfig.CreateDefault().OcrLanguage;
    }

    public override void CancelRunningTasks()
    {
        try { _ocrCts?.Cancel(); } catch { /* ignore */ }
    }

    public void RefreshOcrStatus()
    {
        TxtOcrPath.Text = OcrModelDownloadService.GetModelDirectory();
        if (_ocrDownloader.IsReady())
        {
            TxtOcrStatus.Text = "已安装（可识别中文）";
            TxtOcrStatus.Foreground = OkGreen;
            BtnOcrDownload.Content = "已安装（无需下载）";
            BtnOcrDownload.IsEnabled = false;
            BtnOcrDownload.ToolTip = "中文 OCR 模型已安装。如需重新下载，请先删除模型文件。";
        }
        else
        {
            TxtOcrStatus.Text = "未安装（当前只能识别英文）";
            TxtOcrStatus.Foreground = WarnOrange;
            BtnOcrDownload.Content = "下载中文 OCR 模型（约 16MB）";
            BtnOcrDownload.IsEnabled = true;
            BtnOcrDownload.ToolTip = null;
        }
    }

    private void BtnOcrDownload_Click(object sender, RoutedEventArgs e) => _ = StartOcrDownloadAsync();
    private void BtnOcrCancel_Click(object sender, RoutedEventArgs e) => _ocrCts?.Cancel();

    public async Task<bool> StartOcrDownloadAsync()
    {
        BtnOcrDownload.IsEnabled = false;
        BtnOcrCancel.Visibility = Visibility.Visible;
        OcrProgressPanel.Visibility = Visibility.Visible;
        PbOcrDownload.Value = 0;
        TxtOcrStatus.Text = "下载中 0%…";
        TxtOcrStatus.Foreground = InfoBlue;
        _ocrCts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            PbOcrDownload.Value = p.percent;
            TxtOcrStatus.Text = $"下载中 {p.percent}%";
            TxtOcrDownloadHint.Text = p.status;
        });

        try
        {
            await _ocrDownloader.DownloadAsync(progress, _ocrCts.Token);
            TxtOcrDownloadHint.Text = "中文 OCR 模型下载完成";
            RefreshOcrStatus();
            Ctx.MarkModelChangedAndPersist();
            return true;
        }
        catch (OperationCanceledException)
        {
            TxtOcrStatus.Text = "已取消下载";
            TxtOcrStatus.Foreground = WarnOrange;
            TxtOcrDownloadHint.Text = string.Empty;
            return false;
        }
        catch (Exception ex)
        {
            TxtOcrStatus.Text = "下载失败：" + ex.Message;
            TxtOcrStatus.Foreground = WarnOrange;
            TxtOcrDownloadHint.Text = string.Empty;
            return false;
        }
        finally
        {
            BtnOcrDownload.IsEnabled = !_ocrDownloader.IsReady();
            BtnOcrCancel.Visibility = Visibility.Collapsed;
            _ocrCts?.Dispose();
            _ocrCts = null;
        }
    }

    private void OpenOcrDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = OcrModelDownloadService.GetModelDirectory();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Ctx.Host, "打开目录失败：" + ex.Message, "文字识别",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenOcrHelp_Click(object sender, RoutedEventArgs e) => Ctx.ShowHelp("ocr");

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "默认识别语言", "OCR 优先识别语言", "中文优先（需中文模型）或英文识别器", "ocr-language", "OCR", "识别语言", "中文", "英文");
        yield return Entry(Key, "OCR 模型管理", "中文 OCR 识别模型下载", "安装约 16MB 的 PP-OCRv5 中文识别模型", "ocr-model", "OCR", "模型", "识别不出中文", "下载", "16MB");
    }
}
