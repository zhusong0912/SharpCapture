namespace SharpCapture.Models;

/// <summary>语言选项：ComboBox 用 Name 显示、Code 作为选中值。</summary>
public sealed class LanguageOption
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";

    public LanguageOption() { }

    public LanguageOption(string code, string name)
    {
        Code = code;
        Name = name;
    }
}

/// <summary>
/// 统一语言目录。源语言含「自动识别」，目标语言只有具体语言。
/// 各翻译引擎用 MsCode / GoogleCode / PromptName / SpeechCulture 做代码转换。
/// </summary>
public static class LanguageCatalog
{
    private static readonly LanguageOption[] All =
    {
        new("auto", "自动识别"),
        new("zh-CN", "简体中文"),
        new("zh-TW", "繁体中文"),
        new("en", "英语"),
        new("ja", "日语"),
        new("ko", "韩语"),
        new("fr", "法语"),
        new("de", "德语"),
        new("es", "西班牙语"),
        new("ru", "俄语")
    };

    public static IReadOnlyList<LanguageOption> SourceOptions => All;
    public static IReadOnlyList<LanguageOption> TargetOptions => All.Where(o => o.Code != "auto").ToArray();

    public static bool IsAuto(string? code) => string.IsNullOrWhiteSpace(code) || code.Equals("auto", StringComparison.OrdinalIgnoreCase);

    public static LanguageOption Get(string? code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            var found = All.FirstOrDefault(o => o.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return All[0];
    }

    /// <summary>目标语言不能是 auto；源/目标相同时自动切到另一种语言</summary>
    public static string FlipTarget(string target, string source)
    {
        if (IsAuto(target)) return IsAuto(source) ? "zh-CN" : FlipTarget("zh-CN", source);
        if (IsAuto(source) || !target.Equals(source, StringComparison.OrdinalIgnoreCase)) return Get(target).Code;

        return source.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
               source.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
            ? "en"
            : "zh-CN";
    }

    /// <summary>写进 LLM prompt 的语言名称</summary>
    public static string PromptName(string code)
    {
        if (IsAuto(code)) return "原文语言（自动识别）";
        return Get(code).Name;
    }

    /// <summary>微软翻译接口代码；auto 传空字符串让其自动识别</summary>
    public static string MsCode(string code)
    {
        if (IsAuto(code)) return "";
        return Get(code).Code switch
        {
            "zh-CN" => "zh-Hans",
            "zh-TW" => "zh-Hant",
            _ => Get(code).Code
        };
    }

    /// <summary>谷歌翻译接口代码</summary>
    public static string GoogleCode(string code) => IsAuto(code) ? "auto" : Get(code).Code;

    /// <summary>SAPI 选语音用的 culture 名</summary>
    public static string SpeechCulture(string code)
    {
        if (IsAuto(code)) return "en-US";
        return Get(code).Code switch
        {
            "zh-CN" => "zh-CN",
            "zh-TW" => "zh-TW",
            "en" => "en-US",
            "ja" => "ja-JP",
            "ko" => "ko-KR",
            "fr" => "fr-FR",
            "de" => "de-DE",
            "es" => "es-ES",
            "ru" => "ru-RU",
            _ => "en-US"
        };
    }
}
