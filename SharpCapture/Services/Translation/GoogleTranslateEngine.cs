using System.Net;
using System.Text.Json;
using SharpCapture.Models;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 谷歌翻译（免费、免密钥，走 translate.googleapis.com 的 gtx 公共端点）。
/// 国内直连可能不通，受系统代理影响；失败由 TranslateWorkflow 统一回退本地引擎。
/// </summary>
public sealed class GoogleTranslateEngine : OnlineEngineBase
{
    public override string Id => "Google";
    public override string DisplayName => "谷歌翻译（免费）";

    private const string Endpoint = "https://translate.googleapis.com/translate_a/single";

    public override async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct = default)
    {
        try
        {
            var source = ResolveSource(text, from);
            var target = ResolveTarget(to, source);

            var url = $"{Endpoint}?client=gtx&sl={LanguageCatalog.GoogleCode(source)}" +
                      $"&tl={LanguageCatalog.GoogleCode(target)}&dt=t&q={Uri.EscapeDataString(text)}";

            var json = await GetHttp().GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 返回结构：[[["译文","原文",...],...], ...]
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                throw new InvalidOperationException("接口返回内容为空");

            var sb = new System.Text.StringBuilder();
            foreach (var segment in root[0].EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0)
                {
                    var piece = segment[0].GetString();
                    if (piece != null) sb.Append(piece);
                }
            }
            return Clean(sb.ToString());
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
