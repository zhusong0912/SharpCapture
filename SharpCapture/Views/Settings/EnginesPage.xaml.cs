using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using SharpCapture.Models;
using SharpCapture.Services.Translation;

namespace SharpCapture.Views.Settings;

public partial class EnginesPage : SettingsPageBase
{
    private static readonly string[] EngineIds = { "Microsoft", "Bilibili", "MyMemory", "Google", "OpenAiCompatible", "QwenGguf" };

    private static readonly Dictionary<string, string> EngineTitles = new()
    {
        ["Microsoft"] = "微软翻译（免费）",
        ["Bilibili"] = "B站翻译（免费）",
        ["MyMemory"] = "MyMemory 翻译（免费）",
        ["Google"] = "谷歌翻译（免费）",
        ["OpenAiCompatible"] = "自定义 OpenAI 接口",
        ["QwenGguf"] = "Qwen2.5 本地模型"
    };

    private static readonly Dictionary<string, string> EngineHints = new()
    {
        ["Microsoft"] = "免费、免密钥，国内可直连。使用 Edge 翻译新端点，无需下载模型；翻译内容会发送到微软服务。",
        ["Bilibili"] = "B站 Index-Translate 免费大模型翻译，免注册免密钥，国内直连，质量较好。翻译内容会发送到 B站服务。",
        ["MyMemory"] = "官方公开免费翻译 API，免密钥、国内可直连。匿名额度约 5000 字符/天，长文本自动分段翻译。",
        ["Google"] = "免费、免密钥，翻译质量较好。国内直连通常不通，默认关闭；需开启系统代理后才可用。",
        ["OpenAiCompatible"] = "兼容标准 /chat/completions 协议，可接智谱 GLM、DeepSeek、OpenAI 等。需填写地址、API Key 和模型名。",
        ["QwenGguf"] = "完全离线，翻译内容不出本机。首次使用需下载约 1.04GB 模型；纯 CPU 可跑，一段短句约 2-4 秒。"
    };

    private readonly Dictionary<string, Border> _rows = new();
    private readonly Dictionary<string, System.Windows.Controls.CheckBox> _switches = new();
    private string _selectedEngineId = "QwenGguf";
    private bool _loading;
    private readonly Geometry? _icon;

    public EnginesPage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoCube");
        _rows["Microsoft"] = RowMicrosoft;
        _rows["Bilibili"] = RowBilibili;
        _rows["MyMemory"] = RowMyMemory;
        _rows["Google"] = RowGoogle;
        _rows["OpenAiCompatible"] = RowOpenAi;
        _rows["QwenGguf"] = RowQwen;
        _switches["Microsoft"] = SwMicrosoft;
        _switches["Bilibili"] = SwBilibili;
        _switches["MyMemory"] = SwMyMemory;
        _switches["Google"] = SwGoogle;
        _switches["OpenAiCompatible"] = SwOpenAi;
        _switches["QwenGguf"] = SwQwen;

        RegisterAnchor("engine-list", CardEngines);
        RegisterAnchor("openai-config", OpenAiPanel);
        RegisterAnchor("network-entry", OnlineNetworkPanel);
    }

    public override string Key => "engines";
    public override string Title => "翻译引擎";
    public override string Group => "翻译";
    public override Geometry? Icon => _icon;
    public override int Order => 4;

    public override void Load(AppConfig config)
    {
        _loading = true;
        foreach (var id in EngineIds)
            _switches[id].IsChecked = config.IsEngineEnabled(id);

        var id0 = config.TranslateEngine ?? "QwenGguf";
        _selectedEngineId = EngineTitles.ContainsKey(id0) ? id0 : "Microsoft";
        var online = config.Online ?? new OnlineTranslateConfig();
        TxtOpenAiBaseUrl.Text = online.OpenAiBaseUrl ?? string.Empty;
        TxtOpenAiApiKey.Password = online.OpenAiApiKey ?? string.Empty;
        TxtOpenAiModel.Text = online.OpenAiModel ?? string.Empty;
        ApplyEngineVisibility();
        _loading = false;
    }

    public override void Save(AppConfig config)
    {
        config.TranslateEngine = _selectedEngineId;
        config.Online ??= new OnlineTranslateConfig();
        config.Online.OpenAiBaseUrl = TxtOpenAiBaseUrl.Text.Trim();
        config.Online.OpenAiApiKey = TxtOpenAiApiKey.Password.Trim();
        config.Online.OpenAiModel = TxtOpenAiModel.Text.Trim();
    }

    public override void ResetToDefault()
    {
        var d = AppConfig.CreateDefault();
        _loading = true;
        foreach (var id in EngineIds)
            _switches[id].IsChecked = d.IsEngineEnabled(id);
        TxtOpenAiBaseUrl.Text = string.Empty;
        TxtOpenAiApiKey.Password = string.Empty;
        TxtOpenAiModel.Text = string.Empty;
        _selectedEngineId = d.TranslateEngine;
        ApplyEngineVisibility();
        _loading = false;
    }

    private void EngineRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border row && row.Tag is string id)
        {
            _selectedEngineId = id;
            ApplyEngineVisibility();
        }
    }

    private void EngineToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not System.Windows.Controls.CheckBox sw || sw.Tag is not string id) return;
        var enabledCount = _switches.Values.Count(s => s.IsChecked == true);
        if (sw.IsChecked == false && enabledCount == 0)
        {
            sw.IsChecked = true;
            System.Windows.MessageBox.Show(Ctx.Host, "至少要保留一个开启的翻译引擎。", "锐截 SharpCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Ctx.Config.EngineEnabled[id] = sw.IsChecked == true;
        Save(Ctx.Config);
        Ctx.MarkModelChangedAndPersist();
    }

    private void ApplyEngineVisibility()
    {
        var id = _selectedEngineId;
        TxtEngineTitle.Text = EngineTitles.TryGetValue(id, out var title) ? title : id;
        TxtEngineHint.Text = EngineHints.TryGetValue(id, out var hint) ? hint : string.Empty;
        OpenAiPanel.Visibility = id == "OpenAiCompatible" ? Visibility.Visible : Visibility.Collapsed;
        LocalSummaryPanel.Visibility = id == "QwenGguf" ? Visibility.Visible : Visibility.Collapsed;
        OnlineNetworkPanel.Visibility = id != "QwenGguf" ? Visibility.Visible : Visibility.Collapsed;
        TxtTestResult.Text = string.Empty;

        if (id == "QwenGguf")
        {
            var d = Ctx?.Config ?? new AppConfig();
            var svc = new ModelDownloadService(d.Translate);
            TxtLocalSummary.Text = svc.IsModelReady()
                ? "本地模型状态：已就绪（可离线翻译）。如需更换模型文件请前往本地模型页。"
                : "本地模型状态：未下载（使用本地引擎前请先下载或选择本地模型）。";
        }

        foreach (var kv in _rows)
        {
            var isSel = kv.Key == id;
            kv.Value.Background = isSel ? new SolidColorBrush(Color.FromRgb(0xE9, 0xF2, 0xFF)) : System.Windows.Media.Brushes.Transparent;
            kv.Value.BorderBrush = isSel ? new SolidColorBrush(Color.FromRgb(0xCF, 0xE2, 0xFF)) : System.Windows.Media.Brushes.Transparent;
        }
    }

    private async void BtnTestEngine_Click(object sender, RoutedEventArgs e)
    {
        Save(Ctx.Config);
        Ctx.SetModelChanged(true);

        var engineId = _selectedEngineId;
        if (engineId == "OpenAiCompatible" &&
            (string.IsNullOrWhiteSpace(Ctx.Config.Online.OpenAiBaseUrl) ||
             string.IsNullOrWhiteSpace(Ctx.Config.Online.OpenAiApiKey) ||
             string.IsNullOrWhiteSpace(Ctx.Config.Online.OpenAiModel)))
        {
            TxtTestResult.Text = "请先填写接口地址、API Key 和模型名";
            return;
        }

        BtnTestEngine.IsEnabled = false;
        TxtTestResult.Text = "正在测试…";
        try
        {
            var engine = TranslateEngineFactory.Create(engineId);
            if (engine == null)
            {
                TxtTestResult.Text = "未找到该引擎";
                return;
            }
            await engine.InitializeAsync();
            var result = await engine.TranslateAsync("hello", "en", "", CancellationToken.None);
            TxtTestResult.Text = "成功：" + (result.Length > 40 ? result[..40] + "…" : result);
        }
        catch (Exception ex)
        {
            TxtTestResult.Text = "失败：" + ex.Message;
        }
        finally
        {
            BtnTestEngine.IsEnabled = true;
        }
    }

    private void GoLocalModel_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("local-model", null);
    private void GoAdvanced_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("advanced", "network");

    public override bool TryOpenAnchor(string? anchor)
    {
        if (anchor == "openai-config") _selectedEngineId = "OpenAiCompatible";
        else if (anchor == "network-entry") _selectedEngineId = "Microsoft";
        if (anchor is "openai-config" or "network-entry") ApplyEngineVisibility();
        return base.TryOpenAnchor(anchor);
    }

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        foreach (var id in EngineIds)
            yield return Entry(Key, "翻译引擎", EngineTitles[id] + " 开关", EngineHints[id], "engine-list", "引擎", id, "开关", "模型");
        yield return Entry(Key, "OpenAI 兼容配置", "接口地址 / API Key / 模型名", "自定义 OpenAI 兼容接口的三项配置", "openai-config", "OpenAI", "API", "Key", "接口", "智谱", "DeepSeek");
        yield return Entry(Key, "网络", "在线引擎代理与超时", "前往高级与诊断配置系统代理与超时", "network-entry", "代理", "超时");
        yield return Entry(Key, "测试", "测试翻译", "用当前选中的引擎测试翻译一句英文", "engine-list", "测试");
    }
}
