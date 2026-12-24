using System.IO;
using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views.Settings;

public partial class LocalModelPage : SettingsPageBase
{
    private ModelDownloadService? _downloader;
    private CancellationTokenSource? _cts;
    private readonly Geometry? _icon;

    public LocalModelPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoCube");
        RegisterAnchor("model-status", GgufCard);
        RegisterAnchor("inference-params", CardParams);
    }

    public override string Key => "local-model";
    public override string Title => "本地模型";
    public override string Group => "翻译";
    public override Geometry? Icon => _icon;
    public override int Order => 5;

    public bool IsModelReady => _downloader?.IsModelReady() ?? new ModelDownloadService(Ctx.Config.Translate).IsModelReady();

    public override void Load(AppConfig config)
    {
        TxtThreadCount.Text = config.Translate.ThreadCount.ToString();
        TxtContextSize.Text = config.Translate.ContextSize.ToString();
        TxtGpuLayerCount.Text = config.Translate.GpuLayerCount.ToString();
        TxtParamError.Visibility = Visibility.Collapsed;
        RefreshModelStatus();
    }

    public override void Save(AppConfig config)
    {
        if (int.TryParse(TxtThreadCount.Text.Trim(), out var threads)) config.Translate.ThreadCount = Math.Clamp(threads, 0, 64);
        if (int.TryParse(TxtContextSize.Text.Trim(), out var ctxSize)) config.Translate.ContextSize = Math.Clamp(ctxSize, 512, 1024);
        if (int.TryParse(TxtGpuLayerCount.Text.Trim(), out var gpu)) config.Translate.GpuLayerCount = Math.Clamp(gpu, 0, 128);
    }

    public override bool Validate(out string? error, out string? anchor)
    {
        error = null;
        anchor = null;
        if (!int.TryParse(TxtThreadCount.Text.Trim(), out var t) || t < 0 || t > 64)
        {
            error = "本地模型线程数请输入 0～64 的整数（0 = 自动）。";
            anchor = "inference-params";
        }
        else if (!int.TryParse(TxtContextSize.Text.Trim(), out var c) || c < 512 || c > 1024)
        {
            error = "上下文长度请输入 512～1024 之间的整数。";
            anchor = "inference-params";
        }
        else if (!int.TryParse(TxtGpuLayerCount.Text.Trim(), out var g) || g < 0 || g > 128)
        {
            error = "GPU 层数请输入 0～128 之间的整数（纯 CPU 请保持 0）。";
            anchor = "inference-params";
        }

        if (error != null)
        {
            ExpParams.IsExpanded = true;
            TxtParamError.Text = error;
            TxtParamError.Visibility = Visibility.Visible;
            return false;
        }
        TxtParamError.Visibility = Visibility.Collapsed;
        return true;
    }

    public override void ResetToDefault()
    {
        var d = new TranslateConfig();
        TxtThreadCount.Text = d.ThreadCount.ToString();
        TxtContextSize.Text = d.ContextSize.ToString();
        TxtGpuLayerCount.Text = d.GpuLayerCount.ToString();
        TxtParamError.Visibility = Visibility.Collapsed;
    }

    public override bool TryOpenAnchor(string? anchor)
    {
        if (anchor == "inference-params") ExpParams.IsExpanded = true;
        return base.TryOpenAnchor(anchor);
    }

    public override void CancelRunningTasks()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
    }

    private bool IsCustomModel() =>
        Ctx.Config.Translate.ExpectedFileSize <= 0 ||
        !string.Equals(Ctx.Config.Translate.GgufFileName, TranslateConfig.DefaultGgufFileName, StringComparison.OrdinalIgnoreCase);

    public void RefreshModelStatus()
    {
        _downloader = new ModelDownloadService(Ctx.Config.Translate);
        TxtModelPath.Text = _downloader.ModelPath;
        if (_downloader.IsModelReady())
        {
            TxtModelStatus.Text = IsCustomModel() ? "已就绪（本地模型，可离线翻译）" : "已就绪（可离线翻译）";
            TxtModelStatus.Foreground = OkGreen;
            BtnDownload.Content = IsCustomModel() ? "已安装本地模型（无需下载）" : "已安装（无需下载）";
            BtnDownload.IsEnabled = false;
            BtnDownload.ToolTip = "翻译模型已就绪。如需更换，请使用「选择本地模型…」。";
            Ctx.SetModelDownloadSucceeded(true);
        }
        else
        {
            TxtModelStatus.Text = "未下载";
            TxtModelStatus.Foreground = WarnOrange;
            BtnDownload.Content = "下载模型（约 1.04GB）";
            BtnDownload.IsEnabled = true;
            BtnDownload.ToolTip = null;
        }
    }

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        if (IsCustomModel())
        {
            var r = System.Windows.MessageBox.Show(Ctx.Host,
                "将下载官方默认模型 Qwen2.5-1.5B-Instruct（约 1.04GB）并替换当前启用的本地模型，是否继续？",
                "下载默认模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;

            Ctx.Config.Translate.GgufFileName = TranslateConfig.DefaultGgufFileName;
            Ctx.Config.Translate.ExpectedFileSize = TranslateConfig.DefaultFileSize;
            Ctx.Config.Translate.DownloadUrlTemplate = TranslateConfig.DefaultDownloadUrlTemplate;
            Ctx.SetModelChanged(true);
            _downloader = new ModelDownloadService(Ctx.Config.Translate);
            TxtModelPath.Text = _downloader.ModelPath;
        }
        _ = StartDownloadAsync();
    }

    private async void BtnChooseModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地 GGUF 翻译模型",
            Filter = "GGUF 模型文件 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dlg.ShowDialog(Ctx.Host) != true) return;

        var src = dlg.FileName;
        if (!LocalModelInstaller.IsValidGguf(src, out var error))
        {
            System.Windows.MessageBox.Show(Ctx.Host, error, "无法使用该模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var modelsDir = ModelLocator.GetModelsDirectory();
        var destPath = Path.Combine(modelsDir, Path.GetFileName(src));
        var samePath = string.Equals(Path.GetFullPath(src), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase);
        if (!samePath && File.Exists(destPath))
        {
            var r = System.Windows.MessageBox.Show(Ctx.Host,
                $"Models 目录下已存在同名文件 {Path.GetFileName(src)}，是否覆盖？",
                "选择本地模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
        }

        BtnChoose.IsEnabled = false;
        BtnDownload.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        PbDownload.IsIndeterminate = true;
        TxtModelStatus.Text = "正在导入本地模型…";
        TxtModelStatus.Foreground = NormalGray;
        TxtDownloadStatus.Text = "正在校验模型文件…";

        try
        {
            var progress = new Progress<string>(s => TxtDownloadStatus.Text = s);
            var installed = await Task.Run(() => LocalModelInstaller.Install(src, modelsDir, progress));

            Ctx.Config.Translate.GgufFileName = Path.GetFileName(installed);
            Ctx.Config.Translate.ExpectedFileSize = 0;
            Ctx.Config.Translate.DownloadUrlTemplate = TranslateConfig.DefaultDownloadUrlTemplate;
            Ctx.SetModelDownloadSucceeded(true);

            PbDownload.IsIndeterminate = false;
            PbDownload.Value = 100;
            TxtDownloadStatus.Text = $"已启用本地模型：{Path.GetFileName(installed)}";
            Ctx.MarkModelChangedAndPersist();
        }
        catch (Exception ex)
        {
            PbDownload.IsIndeterminate = false;
            TxtDownloadStatus.Text = "导入失败：" + ex.Message;
            System.Windows.MessageBox.Show(Ctx.Host, "导入模型失败：" + ex.Message, "选择本地模型",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnChoose.IsEnabled = true;
            RefreshModelStatus();
        }
    }

    public async Task<bool> StartDownloadAsync()
    {
        _downloader ??= new ModelDownloadService(Ctx.Config.Translate);
        BtnDownload.IsEnabled = false;
        BtnChoose.IsEnabled = false;
        BtnCancel.Visibility = Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Visible;
        PbDownload.IsIndeterminate = false;
        PbDownload.Value = 0;
        TxtDownloadStatus.Text = "正在连接镜像服务器…";
        TxtModelStatus.Text = "下载中…";
        TxtModelStatus.Foreground = InfoBlue;
        _cts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            PbDownload.Value = p.percent;
            TxtDownloadStatus.Text = $"下载中 {p.percent}%  {p.status}";
        });

        try
        {
            await _downloader.DownloadAsync(progress, _cts.Token);
            Ctx.SetModelDownloadSucceeded(true);
            TxtDownloadStatus.Text = "下载完成";
            RefreshModelStatus();
            Ctx.MarkModelChangedAndPersist();
            return true;
        }
        catch (OperationCanceledException)
        {
            TxtDownloadStatus.Text = "已取消下载";
            TxtModelStatus.Text = "未下载";
            BtnDownload.IsEnabled = !(_downloader?.IsModelReady() ?? false);
            return false;
        }
        catch (Exception ex)
        {
            TxtDownloadStatus.Text = "下载失败：" + ex.Message;
            TxtModelStatus.Text = "下载失败";
            BtnDownload.IsEnabled = !(_downloader?.IsModelReady() ?? false);
            return false;
        }
        finally
        {
            BtnChoose.IsEnabled = true;
            BtnCancel.Visibility = Visibility.Collapsed;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();
    private void OpenModelHelp_Click(object sender, System.Windows.RoutedEventArgs e) => Ctx.ShowHelp("models");

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "本地模型", "本地翻译模型状态 / 下载 / 导入", "下载约 1.04GB 默认模型或导入自备 GGUF 文件", "model-status", "模型", "GGUF", "下载", "本地模型", "Qwen");
        yield return Entry(Key, "高级推理参数", "线程数 / 上下文长度 / GPU 层数", "本地模型推理性能参数（线程数 0=自动，上下文 512-1024）", "inference-params", "线程", "上下文", "GPU", "推理", "内存", "ContextSize", "ThreadCount");
        yield return Entry(Key, "模型说明", "本地模型使用说明", "模型格式要求、推荐型号、下载渠道与导入步骤", null, "模型说明", "GGUF");
    }
}
