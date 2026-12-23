using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SharpCapture.Services;

namespace SharpCapture.Views;

/// <summary>
/// 文字识别（OCR）结果窗：显示选区识别出的文字，可选中、修改、一键复制。
/// 置顶显示、无边框可拖拽，Esc 或点关闭按钮关闭（只关本窗，不退出程序）。
/// </summary>
public partial class OcrResultWindow : Window
{
    public OcrResultWindow()
    {
        InitializeComponent();
        CopyButton.IsEnabled = false;
    }

    public void SetStatus(string status)
    {
        StatusText.Text = status;
    }

    public void SetText(string text)
    {
        ResultText.Text = text;
        CopyButton.IsEnabled = !string.IsNullOrWhiteSpace(text);
    }

    public void SetHint(string hint)
    {
        HintText.Text = hint;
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

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
