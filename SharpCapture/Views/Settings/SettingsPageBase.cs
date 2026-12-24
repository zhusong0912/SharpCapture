using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;
using SharpCapture.Models;

namespace SharpCapture.Views.Settings;

/// <summary>设置页面基类：封装锚点注册、BringIntoView 跳转 + 边框高亮闪烁、资源查找等通用能力</summary>
public abstract class SettingsPageBase : UserControl, ISettingsPage
{
    protected SettingsContext Ctx { get; private set; } = null!;
    private readonly Dictionary<string, FrameworkElement> _anchors = new(StringComparer.OrdinalIgnoreCase);

    protected SettingsPageBase()
    {
        // 合并公共设置样式（pack 绝对 URI 避免相对路径基准歧义），保证本页 XAML 内的 StaticResource 都能解析到
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SharpCapture;component/Views/Settings/SettingsStyles.xaml", UriKind.Absolute)
        });
    }

    public abstract string Key { get; }
    public abstract string Title { get; }
    public abstract string Group { get; }
    public virtual Geometry? Icon => null;
    public abstract int Order { get; }
    public virtual bool IsReadOnly => false;
    public FrameworkElement View => this;

    public void Initialize(SettingsContext ctx)
    {
        Ctx = ctx;
        OnInitialize();
    }

    protected virtual void OnInitialize() { }

    public abstract void Load(AppConfig config);
    public abstract void Save(AppConfig config);
    public abstract void ResetToDefault();

    public virtual IEnumerable<SettingsSearchEntry> GetSearchEntries() => Enumerable.Empty<SettingsSearchEntry>();

    public virtual bool Validate(out string? error, out string? anchor)
    {
        error = null;
        anchor = null;
        return true;
    }

    public virtual bool HandlePreviewKeyDown(System.Windows.Input.KeyEventArgs e) => false;

    public virtual Task OnNavigatedAsync() => Task.CompletedTask;

    public virtual void CancelRunningTasks() { }

    protected void RegisterAnchor(string anchor, FrameworkElement element)
    {
        if (!string.IsNullOrWhiteSpace(anchor)) _anchors[anchor] = element;
    }

    public virtual bool TryOpenAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return true;
        if (!_anchors.TryGetValue(anchor, out var target)) return false;

        void FocusAndFlash()
        {
            try
            {
                target.BringIntoView();
                if (target is Border b)
                {
                    var brush = new SolidColorBrush(Color.FromRgb(0xED, 0xEF, 0xF2));
                    b.BorderBrush = brush;
                    b.BorderThickness = new Thickness(1.5);
                    var anim = new ColorAnimation
                    {
                        From = Color.FromRgb(0x0A, 0x84, 0xFF),
                        To = Color.FromRgb(0xED, 0xEF, 0xF2),
                        Duration = new Duration(TimeSpan.FromSeconds(1.4))
                    };
                    brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
                }
            }
            catch { /* 页面尚未完成布局时忽略 */ }
        }

        Dispatcher.InvokeAsync(FocusAndFlash, DispatcherPriority.Loaded);
        return true;
    }

    private static readonly Lazy<ResourceDictionary> IconDict = new(() => new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/SharpCapture;component/Views/IconButton.xaml", UriKind.Absolute)
    });

    protected static Geometry? FindIcon(string key)
    {
        try
        {
            return IconDict.Value[key] as Geometry;
        }
        catch
        {
            return null;
        }
    }

    protected static readonly SolidColorBrush OkGreen = new(Color.FromRgb(0x1A, 0x9A, 0x5A));
    protected static readonly SolidColorBrush WarnOrange = new(Color.FromRgb(0xC0, 0x50, 0x1A));
    protected static readonly SolidColorBrush InfoBlue = new(Color.FromRgb(0x0A, 0x84, 0xFF));
    protected static readonly SolidColorBrush NormalGray = new(Color.FromRgb(0x66, 0x6B, 0x72));

    public static SettingsSearchEntry Entry(string pageKey, string section, string title, string description,
        string? anchor, params string[] keywords) => new()
    {
        PageKey = pageKey,
        Section = section,
        Title = title,
        Description = description,
        AnchorName = anchor,
        Keywords = keywords
    };
}
