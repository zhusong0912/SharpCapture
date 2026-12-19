using System.Windows;
using System.Windows.Input;

namespace SharpCapture.Views;

/// <summary>输入翻译的文本框。确定后把文本放到 InputText，DialogResult=true。</summary>
public partial class InputTextWindow : Window
{
    public string InputText { get; private set; } = string.Empty;

    public InputTextWindow()
    {
        InitializeComponent();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        InputBox.Focus();
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        InputText = InputBox.Text.Trim();
        DialogResult = !string.IsNullOrEmpty(InputText);
        if (DialogResult == true) Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        base.OnKeyDown(e);
    }
}
