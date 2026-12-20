using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// B站 Index-Translate 免费翻译（2026 年上线，免注册、免 API Key、国内直连）。
/// OpenAI 兼容端点，模型 Index-Translate-35B-A3B；必须关闭思考模式，否则思考文本会顶掉译文。
/// 参考：https://github.com/bilibili/Index-Translate
/// </summary>
public sealed class BilibiliTranslateEngine : OnlineEngineBase
{
    public override string Id => "Bilibili";
    public override string DisplayName => "B站翻译（免费）";

    private const string Endpoint = "https://index-translate.bilibili.com/v1/chat/completions";
    private const string Model = "Index-Translate-35B-A3B";

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);
            var sourceName = LanguageCatalog.PromptName(source);
            var targetName = LanguageCatalog.PromptName(target);

            var prompt = $"请把以下文本从{sourceName}翻译成{targetName}。" +
                         "只输出翻译结果本身，不要任何解释、注释或原文。\n\n" + text;

            var body = JsonSerializer.Serialize(new
            {
                model = Model,
                messages = new[] { new { role = "user", content = prompt } },
                temperature = 0,
                max_tokens = 4096,
                chat_template_kwargs = new { enable_thinking = false }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", "Index-Translate-Client/1.0");

            var resp = await GetHttp().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"翻译接口返回 HTTP {(int)resp.StatusCode}");

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                throw new InvalidOperationException("接口返回内容为空");

            var content = choices[0].GetProperty("message").GetProperty("content").GetString();
            var result = Clean(content);
            // 思考模式若意外开启，content 里可能带 <think>…</think>，剥掉
            var tag = result.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (tag >= 0) result = result[(tag + 8)..].Trim();
            if (string.IsNullOrWhiteSpace(result))
                throw new InvalidOperationException("译文为空（可能被思考内容占用）");

            return result;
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
