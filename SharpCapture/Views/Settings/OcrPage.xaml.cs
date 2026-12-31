using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views.Settings;

public partial class OcrPage : SettingsPageBase
{
    private readonly OcrModelDownloadService _ocrDownloader = new();
    private CancellationTokenSource? _ocrCts;
    private string _loadedLang = "ch";
    private string _loadedRecModel = OcrModelDownloadService.ModelKeyMobile;
    private bool _refreshingModelCombo;
    private bool _downloading;
    private readonly Geometry? _icon;

    public OcrPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoOcr");
        RegisterAnchor("ocr-language", CardOcrLang);
        RegisterAnchor("ocr-model", CardOcrModel);
        Loaded += (_, _) =>
        {
            if (System.Windows.Application.Current is App app)
                app.OcrModelStateChanged += OnAppOcrModelStateChanged;
            RefreshActiveModel();
        };
        Unloaded += (_, _) =>
        {
            if (System.Windows.Application.Current is App app)
                app.OcrModelStateChanged -= OnAppOcrModelStateChanged;
        };
    }

    private void OnAppOcrModelStateChanged() => RefreshActiveModel();

    private void RefreshOcrModelStatus_Click(object sender, RoutedEventArgs e)
    {
        RefreshOcrStatus();
        RefreshActiveModel();
    }

    public override string Key => "ocr";
    public override string Title => "文字识别（OCR）";
    public override string Group => "文字识别";
    public override Geometry? Icon => _icon;
    public override int Order => 6;

    /// <summary>默认最小中文模型是否就绪（供缺模型自动下载流程判断）</summary>
    public bool IsModelReady => _ocrDownloader.IsReady();

    public override void Load(AppConfig config)
    {
        _loadedLang = string.Equals(config.OcrLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ch";
        CmbOcrLanguage.SelectedValue = _loadedLang;
        _loadedRecModel = NormalizeModelKey(config.OcrRecModel);
        RefreshOcrStatus();
    }

    public override void Save(AppConfig config)
    {
        var lang = CmbOcrLanguage.SelectedValue as string ?? "ch";
        var recModel = CmbOcrRecModel.SelectedValue as string ?? _loadedRecModel;
        config.OcrLanguage = lang;
        config.OcrRecModel = recModel;
        if (!string.Equals(lang, _loadedLang, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(recModel, _loadedRecModel, StringComparison.OrdinalIgnoreCase))
        {
            _loadedLang = lang;
            _loadedRecModel = recModel;
            // 语言或模型变化后释放旧 OCR 工作流，下次识别按新配置加载
            Ctx.SetModelChanged(true);
        }
    }

    public override void ResetToDefault()
    {
        var defaults = AppConfig.CreateDefault();
        CmbOcrLanguage.SelectedValue = defaults.OcrLanguage;
        _loadedRecModel = defaults.OcrRecModel;
        RefreshOcrStatus();
    }

    public override void CancelRunningTasks()
    {
        try { _ocrCts?.Cancel(); } catch { /* ignore */ }
    }

    private static string NormalizeModelKey(string? key) =>
        key?.ToLowerInvariant() switch
        {
            OcrModelDownloadService.ModelKeyV6 => OcrModelDownloadService.ModelKeyV6,
            OcrModelDownloadService.ModelKeyServer => OcrModelDownloadService.ModelKeyServer,
            _ => OcrModelDownloadService.ModelKeyMobile
        };

    /// <summary>刷新已安装模型列表、选择框与下载按钮状态</summary>
    public void RefreshOcrStatus()
    {
        TxtOcrPath.Text = OcrModelDownloadService.GetModelDirectory();
        var readyMobile = _ocrDownloader.IsReady();
        var readyV6 = _ocrDownloader.IsV6Ready();
        var readyServer = _ocrDownloader.IsServerReady();
        var readyCount = (readyMobile ? 1 : 0) + (readyV6 ? 1 : 0) + (readyServer ? 1 : 0);

        var missing = new List<string>();
        if (!readyMobile) missing.Add("mobile");
        if (!readyV6) missing.Add("v6");
        if (!readyServer) missing.Add("server");

        TxtOcrStatus.Text = missing.Count == 0
            ? "3 个模型均已安装，可随时切换"
            : $"已安装 {readyCount}/3 个中文模型（未安装：{string.Join("、", missing)}）";
        TxtOcrStatus.Foreground = readyMobile ? OkGreen : WarnOrange;

        // 选择框只列出本地已安装的模型；未下载的模型请先点下方按钮下载
        _refreshingModelCombo = true;
        try
        {
            CmbOcrRecModel.Items.Clear();
            if (readyMobile)
                AddModelItem(OcrModelDownloadService.ModelKeyMobile, "PP-OCRv5 mobile（默认最小，约 16MB）");
            if (readyV6)
                AddModelItem(OcrModelDownloadService.ModelKeyV6, "PP-OCRv6 medium（高精度，约 76MB）");
            if (readyServer)
                AddModelItem(OcrModelDownloadService.ModelKeyServer, "PP-OCRv5 server（旧版高精度，约 84MB）");

            var selected = _loadedRecModel switch
            {
                OcrModelDownloadService.ModelKeyV6 when readyV6 => OcrModelDownloadService.ModelKeyV6,
                OcrModelDownloadService.ModelKeyServer when readyServer => OcrModelDownloadService.ModelKeyServer,
                _ when readyMobile => OcrModelDownloadService.ModelKeyMobile,
                _ => null
            };
            CmbOcrRecModel.SelectedValue = selected;
        }
        finally
        {
            _refreshingModelCombo = false;
        }

        BtnDownloadV6.Content = readyV6
            ? "PP-OCRv6 medium 已安装"
            : "下载 PP-OCRv6 medium（推荐，约 76MB）";
        BtnDownloadV6.IsEnabled = !readyV6 && !_downloading;

        BtnDownloadServer.Content = readyServer
            ? "PP-OCRv5 server 已安装"
            : "下载 PP-OCRv5 server（约 84MB）";
        BtnDownloadServer.IsEnabled = !readyServer && !_downloading;

        RefreshActiveModel();
    }

    private void AddModelItem(string key, string label)
    {
        CmbOcrRecModel.Items.Add(new ComboBoxItem { Tag = key, Content = label });
    }

    private void CmbOcrRecModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingModelCombo || !IsLoaded) return;
        var key = CmbOcrRecModel.SelectedValue as string;
        if (string.IsNullOrEmpty(key) || key == _loadedRecModel) return;

        // 选择已安装模型后立即生效并保存配置
        _loadedRecModel = key;
        Ctx.MarkModelChangedAndPersist();
        RefreshActiveModel();
    }

    /// <summary>显示当前实际加载（或下一次识别将加载）的 OCR 识别模型</summary>
    public void RefreshActiveModel()
    {
        if (System.Windows.Application.Current is not App app)
        {
            TxtActiveOcrModel.Text = "未知";
            TxtActiveOcrModelHint.Text = string.Empty;
            return;
        }

        var status = app.GetOcrModelStatus();
        TxtActiveOcrModel.Text = status.DisplayName;
        TxtActiveOcrModel.Foreground = status.FileName switch
        {
            OcrModelDownloadService.V6RecFileName or OcrModelDownloadService.ServerRecFileName => OkGreen,
            OcrModelDownloadService.RecFileName => InfoBlue,
            _ => WarnOrange
        };

        if (!status.IsChineseLanguage)
        {
            TxtActiveOcrModelHint.Text = "当前优先识别语言为英文，使用内置英文识别器；如需识别中文，请在上方把语言设为「中文」。";
        }
        else if (status.FileName == OcrModelDownloadService.V6RecFileName)
        {
            TxtActiveOcrModelHint.Text = status.IsLoaded
                ? "高精度模型已启用：表格小字与形近字（如「石膏板」）识别更准确。"
                : "高精度模型已选中，下一次识别/贴图将自动加载启用。";
        }
        else if (status.FileName == OcrModelDownloadService.ServerRecFileName)
        {
            TxtActiveOcrModelHint.Text = status.IsLoaded
                ? "PP-OCRv5 server 高精度模型已启用，可随时在上方切换其他已安装模型。"
                : "PP-OCRv5 server 已选中，下一次识别/贴图将自动加载启用。";
        }
        else if (status.FileName == OcrModelDownloadService.RecFileName)
        {
            TxtActiveOcrModelHint.Text = "默认最小模型，开箱即用；若表格小字或形近字识别不准，可下载 PP-OCRv6 medium 后自动切换。";
        }
        else
        {
            TxtActiveOcrModelHint.Text = "未检测到中文识别模型，当前使用内置英文识别器。";
        }
    }

    private void BtnDownloadV6_Click(object sender, RoutedEventArgs e) => _ = StartDownloadAsync(OcrModelDownloadService.ModelKeyV6);
    private void BtnDownloadServer_Click(object sender, RoutedEventArgs e) => _ = StartDownloadAsync(OcrModelDownloadService.ModelKeyServer);
    private void BtnOcrCancel_Click(object sender, RoutedEventArgs e) => _ocrCts?.Cancel();

    /// <summary>兼容缺模型自动下载流程：只下载随包应自带的最小中文模型</summary>
    public async Task<bool> StartOcrDownloadAsync()
    {
        if (IsModelReady) return true;
        return await StartDownloadAsync(OcrModelDownloadService.ModelKeyMobile);
    }

    private async Task<bool> StartDownloadAsync(string modelKey)
    {
        if (_downloading) return false;
        _downloading = true;
        BtnDownloadV6.IsEnabled = false;
        BtnDownloadServer.IsEnabled = false;
        BtnOcrCancel.Visibility = Visibility.Visible;
        OcrProgressPanel.Visibility = Visibility.Visible;
        PbOcrDownload.Value = 0;
        TxtOcrStatus.Text = "下载中 0%…";
        TxtOcrStatus.Foreground = InfoBlue;
        TxtOcrDownloadHint.Text = "正在准备下载…";
        _ocrCts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            PbOcrDownload.Value = p.percent;
            TxtOcrStatus.Text = $"下载中 {p.percent}%";
            TxtOcrDownloadHint.Text = p.status;
        });

        string? finalStatus = null;
        try
        {
            await _ocrDownloader.DownloadModelAsync(modelKey, progress, _ocrCts.Token);
            // 下载完成后自动切换为刚下载的模型并立即生效
            _loadedRecModel = modelKey;
            Ctx.MarkModelChangedAndPersist();
            RefreshOcrStatus();
            TxtOcrDownloadHint.Text = $"已下载并自动切换为 {OcrService.GetModelDisplayName(OcrModelDownloadService.GetRecFileName(modelKey))}";
            return true;
        }
        catch (OperationCanceledException)
        {
            finalStatus = "已取消下载";
            return false;
        }
        catch (Exception ex)
        {
            finalStatus = "下载失败：" + ex.Message;
            return false;
        }
        finally
        {
            _downloading = false;
            BtnOcrCancel.Visibility = Visibility.Collapsed;
            RefreshOcrStatus();
            if (finalStatus != null)
            {
                TxtOcrStatus.Text = finalStatus;
                TxtOcrStatus.Foreground = WarnOrange;
                TxtOcrDownloadHint.Text = string.Empty;
            }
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
        yield return Entry(Key, "OCR 识别模型", "中文 OCR 模型选择与下载", "默认最小模型，识别不准时下载高精度模型并自动切换", "ocr-model", "OCR", "模型", "识别不准", "石膏板", "下载", "切换");
    }
}
