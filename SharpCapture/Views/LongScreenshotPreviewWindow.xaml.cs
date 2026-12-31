using System.Windows;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 滚动长截图结果预览窗：纵向滚动查看拼接后的长图，支持复制到剪贴板、保存为 PNG。
/// 关闭窗口时释放传入的长图 Bitmap。
/// </summary>
public partial class LongScreenshotPreviewWindow : Window
{
    private readonly System.Drawing.Bitmap _bitmap;
    private readonly System.Windows.Media.Imaging.BitmapSource _source;

    public LongScreenshotPreviewWindow(System.Drawing.Bitmap bitmap, int frames, string message)
    {
        InitializeComponent();
        _bitmap = bitmap;
        _source = ScreenCaptureService.ToBitmapSource(bitmap);
        PreviewImage.Source = _source;

        Title = $"长截图预览 · {bitmap.Width} × {bitmap.Height}";
        TxtInfo.Text = $"{bitmap.Width} × {bitmap.Height} px · {frames} 帧";
        TxtHint.Text = message;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            TxtHint.Text = ClipboardHelper.SetImage(_source).FriendlyMessage;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "复制失败：" + ex.Message;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // 长截图同样按设置的保存格式（P0-12）
        var format = AppState.Config?.SaveFormat;
        var ext = CaptureExport.GetExtension(format);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = CaptureExport.GetDialogFilter(format),
            FileName = $"SharpCapture_Long_{DateTime.Now:yyyyMMdd_HHmmss}{ext}"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            CaptureExport.Save(_bitmap, dlg.FileName, format);
            TxtHint.Text = "已保存：" + System.IO.Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            TxtHint.Text = "保存失败：" + ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) Close();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        try { _bitmap.Dispose(); } catch { /* ignore */ }
    }
}
