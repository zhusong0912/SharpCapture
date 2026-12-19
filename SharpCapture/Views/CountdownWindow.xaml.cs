using System.Windows;

namespace SharpCapture.Views;

/// <summary>延时截图倒计时浮层：屏幕居中显示剩余秒数，不抢焦点、不拦截鼠标。</summary>
public partial class CountdownWindow : Window
{
    public CountdownWindow()
    {
        InitializeComponent();
    }

    /// <summary>更新剩余秒数</summary>
    public void SetSeconds(int seconds)
    {
        TxtSeconds.Text = Math.Max(0, seconds).ToString();
    }

    /// <summary>在主屏工作区居中显示</summary>
    public void ShowCentered()
    {
        Show();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + (wa.Height - ActualHeight) / 2 - 40;
    }
}
