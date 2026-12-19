using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 微软 Edge 翻译（免费、免密钥）。
/// 流程：GET edge.microsoft.com/translate/auth 取临时令牌 → POST api-edge.cognitive.microsofttranslator.com。
/// 令牌有时效，每次翻译前刷新；失败由 TranslateWorkflow 统一回退本地引擎。
/// </summary>
public sealed class MicrosoftTranslateEngine : OnlineEngineBase
{
    public override string Id => "Microsoft";
    public override string DisplayName => "微软翻译（免费）";

    private const string AuthUrl = "https://edge.microsoft.com/translate/auth";
    private const string TranslateUrl =
        "https://api-edge.cognitive.microsofttranslator.com/translate?api-version=3.0";

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);
            var http = GetHttp();

            // 1. 取临时令牌（微软 Edge 免费接口，无需注册）
            var auth = await http.GetAsync(AuthUrl, ct);
            if (!auth.IsSuccessStatusCode)
                throw new InvalidOperationException($"获取翻译令牌失败（HTTP {(int)auth.StatusCode}）");
            var token = (await auth.Content.ReadAsStringAsync(ct)).Trim();
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("翻译令牌为空（可能被网络代理拦截）");

            // 2. 调用翻译接口
            var url = $"{TranslateUrl}&from={LanguageCatalog.MsCode(source)}&to={LanguageCatalog.MsCode(target)}";
            var body = JsonSerializer.Serialize(new[] { new { Text = text } });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

            var resp = await http.SendAsync(req, ct);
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
            // HttpClient 超时抛 TaskCanceledException，但外部取消时不应回退
            throw TranslateFailure(DisplayName, new TimeoutException("请求超时"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateFailure(DisplayName, ex);
        }
    }
}
