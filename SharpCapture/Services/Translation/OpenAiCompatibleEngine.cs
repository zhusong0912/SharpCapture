using System.Net.Http;
using System.Text;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 自定义 OpenAI 兼容接口：智谱 GLM / DeepSeek / OpenAI / 通义 等。
/// 使用标准 /chat/completions 协议，只取 choices[0].message.content。
/// </summary>
public sealed class OpenAiCompatibleEngine : OnlineEngineBase
{
    public override string Id => "OpenAiCompatible";
    public override string DisplayName => "自定义 OpenAI 接口";

    public override bool IsReady
    {
        get
        {
            var cfg = OnlineConfig;
            return !string.IsNullOrWhiteSpace(cfg.OpenAiBaseUrl)
                   && !string.IsNullOrWhiteSpace(cfg.OpenAiApiKey)
                   && !string.IsNullOrWhiteSpace(cfg.OpenAiModel);
        }
    }

    public override Task InitializeAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!IsReady)
            throw new InvalidOperationException("请先在设置里填写接口地址、API Key 和模型名。");
        progress?.Report($"{DisplayName} 已就绪");
        return Task.CompletedTask;
    }

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        var cfg = OnlineConfig;
        if (!IsReady)
            throw new InvalidOperationException("自定义接口配置不完整（地址 / Key / 模型名）。");

        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);
            var sourceName = LanguageCatalog.PromptName(source);
            var targetName = LanguageCatalog.PromptName(target);
            var glossaryHint = AppState.Config?.Translate?.BuildGlossaryHint() ?? string.Empty;

            var systemPrompt =
                "你是一个专业翻译引擎。只输出译文，不要解释、不要加引号、不要输出原文。" +
                $"把下面的{sourceName}文本翻译成{targetName}，保持原意和语气。" + glossaryHint;

            var payload = new
            {
                model = cfg.OpenAiModel.Trim(),
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = text }
                },
                temperature = 0,
                stream = false
            };
            var body = JsonSerializer.Serialize(payload);

            using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(cfg.OpenAiBaseUrl))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + cfg.OpenAiApiKey.Trim());

            var resp = await GetHttp().SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"接口返回 HTTP {(int)resp.StatusCode}：{Truncate(raw, 200)}");

            using var doc = JsonDocument.Parse(raw);
            var choices = doc.RootElement.GetProperty("choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new InvalidOperationException("接口未返回翻译结果");

            var content = choices[0].GetProperty("message").GetProperty("content").GetString();
            return Clean(content);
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

    /// <summary>补全 /chat/completions：用户填到域名或 /v4 都能用</summary>
    internal static string BuildEndpoint(string baseUrl)
    {
        var url = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return url;
        return url + "/chat/completions";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
