using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using SharpCapture.Models;
using SharpCapture.Services;

namespace SharpCapture.Views.Settings;

public partial class HotkeysPage : SettingsPageBase
{
    public HotkeysPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoKeyboard");
    }

    private readonly Geometry? _icon;
    public override string Key => "hotkeys";
    public override string Title => "热键";
    public override string Group => "基础";
    public override Geometry? Icon => _icon;
    public override int Order => 2;

    internal static readonly (string Action, string Name, string Desc, string Category, string Icon)[] HotkeyMeta =
    {
        ("Screenshot",          "截图",            "框选后进入标注工具栏（贴图 / 复制 / 保存）", "截图", "IcoRect"),
        ("DelayScreenshot",     "延时 3 秒截图",    "按热键后倒计时 3 秒再开始框选，方便先摆好窗口", "截图", "IcoClock"),
        ("ScreenshotCopy",      "截图复制",        "框选后直接复制到剪贴板，不进入标注工具栏", "截图", "IcoCopy"),
        ("ScreenshotSave",      "截图保存",        "框选后直接弹出保存对话框，保存为 PNG", "截图", "IcoSave"),
        ("ScreenshotPin",       "固定到屏幕",      "框选后直接把图片贴到屏幕上（贴图）", "截图", "IcoPin"),
        ("ScreenshotScroll",    "滚动截图",        "框选后直接进入滚动长截图（手动滚动，左键结束）", "截图", "IcoScroll"),
        ("SilentOcr",           "文本识别",        "框选区域后直接识别文字，弹出识别结果窗", "文字识别", "IcoOcr"),
        ("OcrCopy",             "文本识别后复制",  "框选区域后识别文字，并自动复制到剪贴板", "文字识别", "IcoOcr"),
        ("ScreenshotTranslate", "文本翻译",        "框选区域后直接 OCR → 翻译（不进入标注页）", "翻译", "IcoTranslate"),
        ("ChoiceTranslate",     "划词翻译",        "取选中文字 → 翻译", "翻译", "IcoTranslate"),
        ("InputTranslate",      "输入翻译",        "弹窗输入文字 → 翻译", "翻译", "IcoText"),
    };

    private sealed class HotkeyItem : INotifyPropertyChanged
    {
        public string Action { get; init; } = "";
        public string Name { get; init; } = "";
        public string Desc { get; init; } = "";
        public string Category { get; init; } = "";
        public Geometry? Icon { get; set; }

        private string _display = "未设置";
        public string Display
        {
            get => _display;
            set
            {
                if (_display == value) return;
                _display = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSet)));
            }
        }

        public bool IsSet => !string.IsNullOrWhiteSpace(_display) && _display != "未设置" && _display != "请按组合键…";
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private HotkeyConfig? _capturing;
    private HotkeyItem? _capturingItem;
    private string _capturePrevDisplay = "未设置";
    private readonly List<HotkeyItem> _allHotkeyItems = new();
    private string _hotkeyCategory = "全部";

    public override void Load(AppConfig config)
    {
        CancelCapture();
        _allHotkeyItems.Clear();
        foreach (var meta in HotkeyMeta)
        {
            var cfg = config.Hotkeys.FirstOrDefault(h => h.Action == meta.Action);
            var display = cfg?.Display;
            _allHotkeyItems.Add(new HotkeyItem
            {
                Action = meta.Action,
                Name = meta.Name,
                Desc = meta.Desc,
                Category = meta.Category,
                Icon = FindIcon(meta.Icon),
                Display = string.IsNullOrWhiteSpace(display) ? "未设置" : display
            });
        }
        SelectTab("全部");
        ApplyFilter();
    }

    public override void Save(AppConfig config)
    {
        // 热键在捕获时即写入 config.Hotkeys；若仍在捕获中则退出捕获态避免残留“请按组合键…”显示
        CancelCapture();
    }

    public override void ResetToDefault()
    {
        ApplyDefaultHotkeys(Ctx.Config);
        ApplyFilter();
    }

    private static void ApplyDefaultHotkeys(AppConfig config)
    {
        var defaults = AppConfig.CreateDefault().Hotkeys;
        var known = new HashSet<string>();
        foreach (var d in defaults)
        {
            known.Add(d.Action);
            var cfg = config.Hotkeys.FirstOrDefault(h => h.Action == d.Action);
            if (cfg == null)
            {
                config.Hotkeys.Add(new HotkeyConfig(d.Action, d.Modifiers, d.Key, d.Display));
                continue;
            }
            cfg.Modifiers = d.Modifiers;
            cfg.Key = d.Key;
            cfg.Display = d.Display;
        }
        foreach (var cfg in config.Hotkeys)
        {
            if (known.Contains(cfg.Action)) continue;
            cfg.Modifiers = 0;
            cfg.Key = 0;
            cfg.Display = "未设置";
        }
    }

    private void SelectTab(string category)
    {
        _hotkeyCategory = category;
        if (TabAll == null) return;
        void Apply(System.Windows.Controls.Button b)
        {
            var selected = (b.Tag as string) == category;
            b.Background = selected ? new SolidColorBrush(Color.FromRgb(0xE3, 0xEF, 0xFF)) : System.Windows.Media.Brushes.Transparent;
            b.Foreground = selected ? new SolidColorBrush(Color.FromRgb(0x0A, 0x6F, 0xE8)) : new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x7C));
            b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        Apply(TabAll);
        Apply(TabShot);
        Apply(TabOcr);
        Apply(TabTrans);
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(((FrameworkElement)sender).Tag as string ?? "全部");
        ApplyFilter();
    }

    private void TxtPageFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (HotkeyList == null) return;
        var keyword = TxtPageFilter?.Text?.Trim() ?? string.Empty;
        IEnumerable<HotkeyItem> src = _allHotkeyItems;
        if (_hotkeyCategory != "全部") src = src.Where(i => i.Category == _hotkeyCategory);
        if (keyword.Length > 0)
            src = src.Where(i => i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                              || i.Desc.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                              || i.Display.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        var list = src.ToList();
        HotkeyList.ItemsSource = list;
        if (TxtEmpty != null) TxtEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (TxtHotkeyFilterHint != null) TxtHotkeyFilterHint.Text = list.Count.ToString();
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingItem != null) CancelCapture();
        if (sender is not System.Windows.Controls.Button btn || btn.DataContext is not HotkeyItem item) return;

        var cfg = Ctx.Config.Hotkeys.FirstOrDefault(h => h.Action == item.Action);
        if (cfg == null)
        {
            cfg = new HotkeyConfig(item.Action, 0, 0, "未设置");
            Ctx.Config.Hotkeys.Add(cfg);
        }
        _capturing = cfg;
        _capturingItem = item;
        _capturePrevDisplay = item.Display;
        item.Display = "请按组合键…";
        TxtCaptureHint.Text = "正在捕获：按下组合键，Esc 取消，Backspace/Delete 清除";
    }

    public override bool HandlePreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_capturing == null) return false;
        e.Handled = true;
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            CancelCapture();
            return true;
        }

        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
            or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin or System.Windows.Input.Key.System or System.Windows.Input.Key.None)
            return true;

        if (key is System.Windows.Input.Key.Back or System.Windows.Input.Key.Delete)
        {
            ClearCaptureHotkey();
            return true;
        }

        var mods = Keyboard.Modifiers;
        if (e.Key == System.Windows.Input.Key.System) mods |= ModifierKeys.Alt;
        uint modifierFlags = 0;
        var parts = new List<string>();
        if ((mods & ModifierKeys.Control) != 0) { modifierFlags |= Win32Api.MOD_CONTROL; parts.Add("Ctrl"); }
        if ((mods & ModifierKeys.Alt) != 0) { modifierFlags |= Win32Api.MOD_ALT; parts.Add("Alt"); }
        if ((mods & ModifierKeys.Shift) != 0) { modifierFlags |= Win32Api.MOD_SHIFT; parts.Add("Shift"); }
        if ((mods & ModifierKeys.Windows) != 0) { modifierFlags |= Win32Api.MOD_WIN; parts.Add("Win"); }
        parts.Add(key.ToString());
        if (modifierFlags == 0) return true;

        _capturing.Modifiers = modifierFlags;
        _capturing.Key = (uint)KeyInterop.VirtualKeyFromKey(key);
        _capturing.Display = string.Join("+", parts);
        if (_capturingItem != null) _capturingItem.Display = _capturing.Display;
        _capturing = null;
        _capturingItem = null;
        TxtCaptureHint.Text = "热键修改后关闭设置即自动生效";
        return true;
    }

    private void ClearCaptureHotkey()
    {
        if (_capturing == null) return;
        _capturing.Modifiers = 0;
        _capturing.Key = 0;
        _capturing.Display = "未设置";
        if (_capturingItem != null) _capturingItem.Display = "未设置";
        _capturing = null;
        _capturingItem = null;
        TxtCaptureHint.Text = "热键修改后关闭设置即自动生效";
    }

    private void CancelCapture()
    {
        if (_capturingItem != null) _capturingItem.Display = _capturePrevDisplay;
        _capturing = null;
        _capturingItem = null;
        if (TxtCaptureHint != null) TxtCaptureHint.Text = "热键修改后关闭设置即自动生效";
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e) => ResetToDefault();

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        foreach (var meta in HotkeyMeta)
        {
            var cfg = Ctx?.Config?.Hotkeys.FirstOrDefault(h => h.Action == meta.Action);
            var display = string.IsNullOrWhiteSpace(cfg?.Display) ? "未设置" : cfg!.Display;
            yield return Entry(Key, "热键 · " + meta.Category, meta.Name, $"{meta.Desc}（{display}）", null, "热键", "快捷键", display, meta.Action);
        }
        yield return Entry(Key, "热键", "恢复默认热键", "将热键重置回默认组合键", null, "重置", "默认");
    }
}
