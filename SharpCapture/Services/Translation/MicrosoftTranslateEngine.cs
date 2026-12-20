using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 微软 Edge 翻译（免费、免密钥）。
/// 2026-07-30 起微软下线了旧的 edge.microsoft.com/translate/auth 令牌端点（固定 404），
/// 现改用新端点 POST edge.microsoft.com/translate/translatetext，直接传 JSON 字符串数组，无需令牌。
/// 该端点要求浏览器 User-Agent；失败由 TranslateWorkflow 统一回退本地引擎。
/// </summary>
public sealed class MicrosoftTranslateEngine : OnlineEngineBase
{
    public override string Id => "Microsoft";
    public override string DisplayName => "微软翻译（免费）";

    private const string TranslateUrl =
        "https://edge.microsoft.com/translate/translatetext?from={0}&to={1}&isEnterpriseClient=false";
    private const string BrowserUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);
            var url = string.Format(TranslateUrl,
                Uri.EscapeDataString(LanguageCatalog.MsCode(source)),
                Uri.EscapeDataString(LanguageCatalog.MsCode(target)));

            // 新端点要求 JSON 字符串数组，且必须带浏览器 UA
            var body = JsonSerializer.Serialize(new[] { text });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);

            var resp = await GetHttp().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"翻译接口返回 HTTP {(int)resp.StatusCode}");

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                throw new InvalidOperationException("接口返回内容为空");

            var translations = root[0].GetProperty("translations");
            var translated = translations[0].GetProperty("text").GetString();
            return Clean(translated);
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
}
