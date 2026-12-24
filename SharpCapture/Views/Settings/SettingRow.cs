using System.Windows;
using System.Windows.Controls;

namespace SharpCapture.Views.Settings;

/// <summary>
/// 统一设置行：左列标题+简短说明，右列业务控件。
/// 纯代码布局、不使用 ControlTemplate，因此外部写在标签里的 x:Name 子控件都在页面名称作用域内，不会触发 MC3093。
/// </summary>
public sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty, OnTextChanged));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty, OnTextChanged));

    private readonly Grid _rootGrid;
    private readonly TextBlock _titleBlock;
    private readonly TextBlock _descBlock;
    private readonly ContentPresenter _rightPresenter;
    private bool _syncingContent;

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public SettingRow()
    {
        Margin = new Thickness(0, 0, 0, 14);
        _rootGrid = new Grid();
        _rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        _titleBlock = new TextBlock
        {
            FontSize = 14,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x23, 0x29)),
            TextWrapping = TextWrapping.Wrap
        };
        _descBlock = new TextBlock
        {
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xA0, 0xA8)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        leftPanel.Children.Add(_titleBlock);
        leftPanel.Children.Add(_descBlock);

        _rightPresenter = new ContentPresenter { VerticalAlignment = VerticalAlignment.Center };

        Grid.SetColumn(leftPanel, 0);
        Grid.SetColumn(_rightPresenter, 1);
        _rootGrid.Children.Add(leftPanel);
        _rootGrid.Children.Add(_rightPresenter);

        // ContentControl 的视觉内容固定为布局根；业务子控件由 _rightPresenter 承载
        base.Content = _rootGrid;
        RefreshText();
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        if (_syncingContent || ReferenceEquals(newContent, _rootGrid))
        {
            base.OnContentChanged(oldContent, newContent);
            return;
        }

        _syncingContent = true;
        _rightPresenter.Content = newContent;
        base.Content = _rootGrid;
        base.OnContentChanged(oldContent, _rootGrid);
        _syncingContent = false;
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingRow row) row.RefreshText();
    }

    private void RefreshText()
    {
        _titleBlock.Text = Title;
        _descBlock.Text = Description ?? string.Empty;
        _descBlock.Visibility = string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;
    }
}
