using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 文字识别（OCR）结果窗：显示选区识别出的文字，可选中、修改、一键复制或送入翻译窗口。
/// 无边框可拖拽，默认不置顶、点击窗口外自动关闭；点标题栏图钉可固定置顶。
/// Esc 或点关闭按钮关闭（只关本窗，不退出程序）。
/// </summary>
public partial class OcrResultWindow : Window
{
    private bool _pinned;
    private bool _ready;
    private bool _closing;

    /// <summary>用户点击「翻译」：把（可能已手动修改的）识别文字带入翻译窗口</summary>
    public event Action<string>? TranslateRequested;

    public OcrResultWindow()
    {
        InitializeComponent();
        CopyButton.IsEnabled = false;
        TranslateButton.IsEnabled = false;
        Closing += (_, _) => _closing = true;
        ApplyPinState();
    }

    public void SetStatus(string status)
    {
        StatusText.Text = status;
    }

    public void SetText(string text)
    {
        ResultText.Text = text;
        var hasText = !string.IsNullOrWhiteSpace(text);
        CopyButton.IsEnabled = hasText;
        TranslateButton.IsEnabled = hasText;
    }

    public void SetHint(string hint)
    {
        HintText.Text = hint;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Topmost = _pinned;
        ApplyPinState();
        Activate();
        _ready = true;
    }

    /// <summary>关闭窗口（只关闭浮窗，不退出程序；防止失活回调在关闭过程中重复调用 Close）</summary>
    private void CloseSafely()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); }
        catch (InvalidOperationException) { /* 已在关闭流程中，忽略 */ }
    }

    /// <summary>默认不置顶时，点击窗口外（窗口失活）自动关闭，与截屏翻译窗口行为一致</summary>
    private void Window_Deactivated(object sender, System.EventArgs e)
    {
        if (!_ready || _closing || !IsVisible || _pinned) return;
        CloseSafely();
    }

    private void ApplyPinState()
    {
        PinButton.Foreground = new SolidColorBrush(_pinned
            ? System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF)
            : System.Windows.Media.Color.FromRgb(0x77, 0x77, 0x77));
        PinButton.ToolTip = _pinned
            ? "取消置顶（恢复点击窗口外自动关闭）"
            : "置顶窗口（置顶后点击窗口外不会自动关闭）";
        EditHintText.Text = _pinned
            ? "可直接选中、修改或复制 · 已置顶，不会自动关闭"
            : "可直接选中、修改或复制 · 点击窗口外自动关闭";
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        Topmost = _pinned;
        ApplyPinState();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractive(e.OriginalSource as DependencyObject)) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private static bool IsInteractive(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is System.Windows.Controls.Primitives.TextBoxBase) return true;
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        var text = ResultText.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            HintText.Text = ClipboardHelper.SetText(text).FriendlyMessage;
        }
        catch (Exception ex)
        {
            HintText.Text = "复制失败：" + ex.Message;
        }
    }

    /// <summary>导出识别结果（P0-11）：TXT / Markdown / JSON</summary>
    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var text = ResultText.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可导出的内容";
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "文本文件|*.txt|Markdown 文件|*.md|JSON 文件|*.json",
            FileName = $"SharpCapture_OCR_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var content = dlg.FilterIndex switch
            {
                2 => $"# 文字识别结果\n\n{text}\n",
                3 => System.Text.Json.JsonSerializer.Serialize(new
                {
                    kind = "ocr",
                    text,
                    exportedAt = DateTime.Now.ToString("s")
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                _ => text
            };
            System.IO.File.WriteAllText(dlg.FileName, content, System.Text.Encoding.UTF8);
            HintText.Text = "已导出：" + System.IO.Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            HintText.Text = "导出失败：" + ex.Message;
        }
    }

    private void TranslateButton_Click(object sender, RoutedEventArgs e)
    {
        var text = ResultText.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可翻译的文字";
            return;
        }
        TranslateRequested?.Invoke(text);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
