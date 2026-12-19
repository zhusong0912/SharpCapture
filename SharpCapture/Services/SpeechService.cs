using System.Globalization;
using SharpCapture.Models;

namespace SharpCapture.Services;

/// <summary>
/// 朗读服务（TTS）：直接调用 Windows 内置 SAPI（SpVoice）COM 组件，无需 NuGet 包、无需联网。
/// 按目标语言挑选已安装的语音（SAPI Language 属性为 LCID 十六进制，如 804=简体中文、409=英文）；
/// 找不到对应语音时回退系统默认语音（多数 Windows 中文系统自带 Huihui/中文语音）。
/// 朗读在 UI 线程发起（STA），Speak 用异步标志，不阻塞界面。
/// </summary>
public sealed class SpeechService
{
    private static readonly SpeechService _instance = new();
    public static SpeechService Instance => _instance;

    private object? _currentVoice; // 当前正在朗读的 SpVoice，用于 Stop

    /// <summary>本机是否可用 SAPI（Windows 均可用；异常时返回 false）</summary>
    public bool IsAvailable
    {
        get
        {
            try { return Type.GetTypeFromProgID("SAPI.SpVoice") != null; }
            catch { return false; }
        }
    }

    /// <summary>
    /// 朗读文本。返回 (是否成功, 提示信息)。
    /// languageCode 用 LanguageCatalog 的统一代码；rate 为语速 -10~10（0 为正常）。
    /// </summary>
    public (bool Ok, string Message) Speak(string text, string languageCode, int rate = 0)
    {
        if (string.IsNullOrWhiteSpace(text)) return (false, "没有可朗读的文字");

        try
        {
            Stop(); // 先停掉上一次朗读，避免重叠

            var type = Type.GetTypeFromProgID("SAPI.SpVoice")
                       ?? throw new InvalidOperationException("未找到 Windows 语音组件（SAPI.SpVoice）");
            dynamic voice = Activator.CreateInstance(type)!;
            _currentVoice = voice;

            // 语速 / 音量
            try { voice.Rate = Math.Clamp(rate, -10, 10); } catch { /* 部分语音不支持 */ }
            try { voice.Volume = 100; } catch { }

            var picked = TrySelectVoiceByLanguage(voice, languageCode);

            // 异步朗读：0 同步会卡 UI；1 = SVSFlagsAsync
            voice.Speak(text, 1);

            var name = picked ?? "系统默认语音";
            return (true, $"朗读中（{name}）");
        }
        catch (Exception ex)
        {
            return (false, "朗读失败：" + ex.Message);
        }
    }

    /// <summary>停止当前朗读</summary>
    public void Stop()
    {
        var voice = _currentVoice;
        if (voice == null) return;
        _currentVoice = null;
        try
        {
            // 2 = SVSFPurgeBeforeSpeak：清空队列并停止
            ((dynamic)voice).Speak(string.Empty, 2);
        }
        catch { /* 忽略停止失败 */ }
    }

    /// <summary>按语言挑选已安装语音，返回语音名；找不到返回 null（保持默认）</summary>
    private static string? TrySelectVoiceByLanguage(dynamic voice, string languageCode)
    {
        try
        {
            var culture = LanguageCatalog.SpeechCulture(languageCode);
            var wantedLcid = GetLcidHex(culture);
            if (wantedLcid == null) return null;

            // 目标语言主 LCID（如 zh-CN=0804 → 04），用于同语种不同地区的宽松匹配
            var wantedPrimary = wantedLcid.Length >= 2 ? wantedLcid[^2..] : wantedLcid;

            dynamic tokens = voice.GetVoices();
            var count = (int)tokens.Count;
            dynamic? fallback = null;
            string? fallbackName = null;

            for (var i = 0; i < count; i++)
            {
                dynamic token = tokens.Item(i);
                string lang;
                string name;
                try
                {
                    lang = (string)token.GetAttribute("Language"); // 十六进制 LCID，如 "804"/"409"
                    name = (string)token.GetAttribute("Name");
                }
                catch { continue; }

                var hex = lang.Trim().ToLowerInvariant().PadLeft(4, '0');
                if (hex == wantedLcid!.ToLowerInvariant())
                {
                    voice.Voice = token;
                    return name;
                }
                if (hex.EndsWith(wantedPrimary, StringComparison.OrdinalIgnoreCase) && fallback == null)
                {
                    fallback = token;
                    fallbackName = name;
                }
            }

            if (fallback != null)
            {
                voice.Voice = fallback;
                return fallbackName;
            }
        }
        catch { /* 挑语音失败就用默认 */ }
        return null;
    }

    /// <summary>把 culture（如 zh-CN）转成 SAPI 用的 LCID 十六进制小写（如 804）</summary>
    private static string? GetLcidHex(string culture)
    {
        try
        {
            var lcid = CultureInfo.GetCultureInfo(culture).LCID;
            return lcid.ToString("x", CultureInfo.InvariantCulture);
        }
        catch
        {
            // 兜底：常见语言硬编码，避免 CultureInfo 在精简系统上缺数据
            return culture.ToLowerInvariant() switch
            {
                "zh-cn" => "804", "zh-tw" => "404", "en-us" => "409", "ja-jp" => "411",
                "ko-kr" => "412", "ru-ru" => "419", "fr-fr" => "40c", "de-de" => "407",
                "es-es" => "c0a", _ => null
            };
        }
    }
}
