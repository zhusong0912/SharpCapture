using System.Windows;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views;

/// <summary>模型下载确认/进度窗。用户点开始后下载，取消则关闭。返回是否下载成功。</summary>
public partial class ModelDownloadWindow : Window
{
    private readonly ModelDownloadService _service;
    private CancellationTokenSource? _cts;

    public bool DownloadSucceeded { get; private set; }

    public ModelDownloadWindow(TranslateConfig config)
    {
        InitializeComponent();
        _service = new ModelDownloadService(config);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        CancelButton.Content = "取消";
        _cts = new CancellationTokenSource();

        var progress = new Progress<(int percent, string status)>(p =>
        {
            ProgressBar.Value = p.percent;
            StatusText.Text = $"下载中 {p.percent}%  {p.status}";
        });

        try
        {
            await _service.DownloadAsync(progress, _cts.Token);
            DownloadSucceeded = true;
            StatusText.Text = "下载完成，正在加载模型…";
            await System.Threading.Tasks.Task.Delay(400);
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消下载";
            StartButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "下载失败：" + ex.Message;
            StartButton.IsEnabled = true;
            StartButton.Content = "重试";
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        DialogResult = false;
        Close();
    }
}
