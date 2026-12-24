using System.Windows;
using System.Windows.Media;
using SharpCapture.Models;

namespace SharpCapture.Views.Settings;

public partial class TranslatePage : SettingsPageBase
{
    private bool _loading;
    private readonly Geometry? _icon;

    public TranslatePage()
    {
        InitializeComponent();
        _icon = FindIcon("IcoTranslate");
        RegisterAnchor("languages", CardLang);
        RegisterAnchor("speech-rate", CardSpeech);
    }

    public override string Key => "translate";
    public override string Title => "翻译（语言与朗读）";
    public override string Group => "翻译";
    public override Geometry? Icon => _icon;
    public override int Order => 3;

    public override void Load(AppConfig config)
    {
        _loading = true;
        CmbSourceLanguage.ItemsSource = LanguageCatalog.SourceOptions;
        CmbTargetLanguage.ItemsSource = LanguageCatalog.TargetOptions;
        CmbSourceLanguage.SelectedValue = LanguageCatalog.Get(config.SourceLanguage).Code;
        var target = LanguageCatalog.Get(config.TargetLanguage).Code;
        if (LanguageCatalog.IsAuto(target)) target = "zh-CN";
        CmbTargetLanguage.SelectedValue = target;
        SldSpeechRate.Value = Math.Clamp(config.SpeechRate, -10, 10);
        UpdateRateText((int)Math.Round(SldSpeechRate.Value));
        _loading = false;
    }

    public override void Save(AppConfig config)
    {
        config.SourceLanguage = CmbSourceLanguage.SelectedValue as string ?? "auto";
        var tgt = CmbTargetLanguage.SelectedValue as string ?? "zh-CN";
        config.TargetLanguage = LanguageCatalog.IsAuto(tgt) ? "zh-CN" : tgt;
        config.SpeechRate = (int)Math.Round(SldSpeechRate.Value);
    }

    public override void ResetToDefault()
    {
        var d = AppConfig.CreateDefault();
        _loading = true;
        CmbSourceLanguage.SelectedValue = d.SourceLanguage;
        CmbTargetLanguage.SelectedValue = d.TargetLanguage;
        SldSpeechRate.Value = d.SpeechRate;
        UpdateRateText(d.SpeechRate);
        _loading = false;
    }

    private void UpdateRateText(int rate)
    {
        if (TxtSpeechRateValue == null) return;
        TxtSpeechRateValue.Text = rate == 0 ? "正常" : rate > 0 ? $"快 +{rate}" : $"慢 {rate}";
    }

    private void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateRateText((int)Math.Round(e.NewValue));
    }

    private void GoEngines_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("engines", null);
    private void GoLocalModel_Click(object sender, RoutedEventArgs e) => Ctx.Navigate("local-model", null);
    private void OpenSpeechHelp_Click(object sender, RoutedEventArgs e) => Ctx.ShowHelp("translate-help");

    public override IEnumerable<SettingsSearchEntry> GetSearchEntries()
    {
        yield return Entry(Key, "语言与默认", "源语言", "原文语言，支持自动识别", "languages", "语言", "源语言", "自动识别");
        yield return Entry(Key, "语言与默认", "目标语言", "默认翻译为哪种语言", "languages", "语言", "目标语言", "语种");
        yield return Entry(Key, "朗读", "朗读语速", "调节译文与原文朗读的速度（Windows 内置语音）", "speech-rate", "朗读", "语速", "语音", "发音");
        yield return Entry(Key, "快捷入口", "管理翻译引擎 / 下载本地模型", "前往翻译引擎开关或本地模型下载页面", null, "引擎", "模型");
    }
}
