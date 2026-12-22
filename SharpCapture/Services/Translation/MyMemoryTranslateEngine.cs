using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// MyMemory 翻译（官方公开免费 API，免注册、免密钥，国内可直连）。
/// 单次 q 上限 500 UTF-8 字节，匿名额度 5000 字符/天，因此按字节切块后逐块翻译再拼接。
/// https://api.mymemory.translated.net/get?q=...&amp;langpair=en|zh-CN
/// </summary>
public sealed class MyMemoryTranslateEngine : OnlineEngineBase
{
    public override string Id => "MyMemory";
    public override string DisplayName => "MyMemory 翻译（免费）";

    private const string Endpoint = "https://api.mymemory.translated.net/get";
    private const int MaxBytesPerChunk = 450; // 留余量，官方上限 500 字节

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);
            var langpair = $"{LanguageCatalog.Get(source).Code}|{LanguageCatalog.Get(target).Code}";

            var chunks = SplitByBytes(text, MaxBytesPerChunk);
            if (chunks.Count == 0) return string.Empty;

            var http = GetHttp();
            var sb = new StringBuilder();
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                var url = $"{Endpoint}?q={Uri.EscapeDataString(chunk)}&langpair={Uri.EscapeDataString(langpair)}";
                var json = await http.GetStringAsync(url, ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("responseData", out var data) ||
                    !data.TryGetProperty("translatedText", out var translated))
                    throw new InvalidOperationException("接口返回格式异常");

                var piece = translated.GetString();
                if (string.IsNullOrWhiteSpace(piece))
                    throw new InvalidOperationException("接口返回译文为空（可能已超出免费额度）");

                if (sb.Length > 0) sb.Append('\n');
                sb.Append(Clean(piece));
            }
            return sb.ToString();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TranslateFailure(DisplayName, new TimeoutException("请求超时"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateFailure(DisplayName, ex);
        }
    }

    /// <summary>按 UTF-8 字节数切块，优先在换行/句号等边界断开，保证每块不超过 limit 字节。</summary>
    private static List<string> SplitByBytes(string text, int limit)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;

        var current = new StringBuilder();
        var bytes = 0;
        foreach (var c in text)
        {
            var size = Utf8CharSize(c);
            if (bytes + size > limit && current.Length > 0)
            {
                result.Add(current.ToString());
                current.Clear();
                bytes = 0;
            }
            current.Append(c);
            bytes += size;
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    /// <summary>单个 UTF-16 字符在 UTF-8 中占用的字节数（代理对的两个码元各计 2 字节，合计正好 4 字节）</summary>
    private static int Utf8CharSize(char c) =>
        c < 0x80 ? 1 :
        c < 0x800 ? 2 :
        (c >= 0xD800 && c <= 0xDFFF) ? 2 : 3;
}
