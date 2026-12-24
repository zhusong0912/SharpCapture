using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SharpCapture.Models;

namespace SharpCapture.Views.Settings;

/// <summary>设置页面统一契约：新增页面实现本接口（或继承 SettingsPageBase）并在注册表登记一行即可接入 Shell</summary>
public interface ISettingsPage
{
    string Key { get; }
    string Title { get; }
    string Group { get; }
    Geometry? Icon { get; }
    int Order { get; }
    bool IsReadOnly { get; }
    FrameworkElement View { get; }

    void Initialize(SettingsContext ctx);
    void Load(AppConfig config);
    void Save(AppConfig config);
    void ResetToDefault();
    IEnumerable<SettingsSearchEntry> GetSearchEntries();
    bool Validate(out string? error, out string? anchor);
    bool TryOpenAnchor(string? anchor);
    bool HandlePreviewKeyDown(System.Windows.Input.KeyEventArgs e);
    Task OnNavigatedAsync();
    void CancelRunningTasks();
}
