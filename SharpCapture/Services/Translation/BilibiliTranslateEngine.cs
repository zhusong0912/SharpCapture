using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// B站 Index-Translate 免费翻译（免注册、免 API Key、国内直连）。
/// 默认使用 Index-Translate-9B；超时或模型服务异常时自动降级到 Index-Translate-2B。
/// OpenAI 兼容端点；必须关闭思考模式，否则思考文本会顶掉译文。
/// 参考：https://github.com/bilibili/Index-Translate
/// </summary>
public sealed class BilibiliTranslateEngine : OnlineEngineBase
{
    public override string Id => "Bilibili";
    public override string DisplayName => "B站翻译（免费）";

    private const string Endpoint = "https://index-translate.bilibili.com/v1/chat/completions";
    private static readonly string[] Models = { "Index-Translate-9B", "Index-Translate-2B" };

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        var source = ResolveSource(text, from);
        var target = ResolveTarget(to, source);
        var sourceName = LanguageCatalog.PromptName(source);
        var targetName = LanguageCatalog.PromptName(target);

        var prompt = $"请把以下文本从{sourceName}翻译成{targetName}。" +
                     "只输出翻译结果本身，不要任何解释、注释或原文。\n\n" + text;

        var totalSeconds = Math.Clamp(OnlineConfig.TimeoutSeconds, 5, 120);
        var started = System.Environment.TickCount64;
        Exception? lastError = null;

        for (var i = 0; i < Models.Length; i++)
        {
            ct.ThrowIfCancellationRequested();

            var elapsedSeconds = (System.Environment.TickCount64 - started) / 1000.0;
            var remainingSeconds = totalSeconds - elapsedSeconds;
            if (i > 0 && remainingSeconds < 3) break;

            // 首选模型最多用总预算的 60%，给备用模型留时间；避免首选卡满超时导致备用根本没机会请求
            var attemptBudget = i == 0
                ? TimeSpan.FromSeconds(Math.Max(4, totalSeconds * 0.6))
                : TimeSpan.FromSeconds(Math.Max(3, remainingSeconds));

            try
            {
                return await RequestOnceAsync(Models[i], prompt, attemptBudget, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // 用户主动取消（Esc / 关窗）不降级、不重试
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                       or InvalidOperationException or JsonException)
            {
                lastError = ex;
            }
        }

        var reason = lastError switch
        {
            OperationCanceledException => "请求超时（备用模型也未响应）",
            InvalidOperationException ie => ie.Message,
            _ => lastError?.Message ?? "网络异常"
        };
        throw TranslateFailure(DisplayName, new InvalidOperationException(reason, lastError));
    }

    private static async Task<string> RequestOnceAsync(
        string model, string prompt, TimeSpan budget, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            model,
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

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);

        using var resp = await GetHttp().SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"模型服务暂时不可用（HTTP {(int)resp.StatusCode}）");

        var json = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("接口返回内容为空");

        var content = choices[0].GetProperty("message").GetProperty("content").GetString();
        var result = Clean(content);
        var tag = result.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (tag >= 0) result = result[(tag + 8)..].Trim();
        if (string.IsNullOrWhiteSpace(result))
            throw new InvalidOperationException("译文为空（可能被思考内容占用）");

        return result;
    }
}
