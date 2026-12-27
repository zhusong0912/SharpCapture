using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpCapture.Services;

/// <summary>一次远程更新的信息（来自 Gitee / GitHub Releases latest）</summary>
public sealed class UpdateInfo
{
    public required Version Version { get; init; }
    public string VersionText => AppInfo.FormatVersion(Version);
    public string TagName { get; init; } = "";
    public string Title { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string ReleaseUrl { get; init; } = "";
    public string SourceName { get; init; } = "";
    public string? AssetName { get; init; }
    public string? DownloadUrl { get; init; }
    public long AssetSize { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public bool HasInstaller => !string.IsNullOrWhiteSpace(DownloadUrl);
}

/// <summary>检查更新的结果</summary>
public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasUpdate { get; init; }
    public UpdateInfo? Latest { get; init; }
    public string Message { get; init; } = "";

    public static UpdateCheckResult Fail(string message) => new() { Success = false, Message = message };
    public static UpdateCheckResult UpToDate(string message) => new() { Success = true, HasUpdate = false, Message = message };
    public static UpdateCheckResult Available(UpdateInfo latest, string message) =>
        new() { Success = true, HasUpdate = true, Latest = latest, Message = message };
}

/// <summary>
/// 远程更新服务：双源（国内 Gitee 优先、GitHub 备用）读取最新版本、比较版本号、
/// 下载安装包并启动安装。不依赖第三方库；下载时按用户选择尝试 Gitee / GitHub / 镜像。
/// </summary>
public static class UpdateService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"SharpCapture/{AppInfo.Version}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private sealed record CheckSource(string Name, string ApiUrl, string FallbackReleasesUrl, TimeSpan Timeout);

    /// <summary>
    /// 检查是否有比当前程序更新的正式版本。
    /// 默认先查国内 Gitee（10 秒超时），失败或不可用再回退 GitHub（15 秒超时）；
    /// 显式选择 GitHub / 镜像时只查 GitHub，保证用户选择可预期。
    /// </summary>
    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        CancellationToken ct = default, string preferredSource = "auto")
    {
        UpdateInfo? best = null;
        string? firstError = null;

        foreach (var source in BuildCheckSources(preferredSource))
        {
            try
            {
                using var perSourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perSourceCts.CancelAfter(source.Timeout);
                var info = await FetchReleaseAsync(source, perSourceCts.Token);
                if (info != null && (best == null || IsPreferred(info, best)))
                    best = info;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return UpdateCheckResult.Fail("已取消检查更新");
            }
            catch (Exception ex)
            {
                firstError ??= $"{source.Name}：{DescribeNetworkError(ex)}";
            }
        }

        if (best == null)
            return UpdateCheckResult.Fail("检查更新失败：" + (firstError ?? "所有更新源均不可用"));

        if (!IsNewer(best.Version, AppInfo.Version))
            return UpdateCheckResult.UpToDate($"当前已是最新版本（{AppInfo.VersionText}）");

        var sourceTag = string.IsNullOrWhiteSpace(best.SourceName) ? "" : $"（来源：{best.SourceName}）";
        return UpdateCheckResult.Available(best, $"发现新版本 {best.VersionText}{sourceTag}");
    }

    private static IReadOnlyList<CheckSource> BuildCheckSources(string preferred) =>
        preferred.ToLowerInvariant() switch
        {
            "gitee" => new[]
            {
                new CheckSource("Gitee", AppInfo.GiteeLatestReleaseApiUrl, AppInfo.GiteeReleasesUrl, TimeSpan.FromSeconds(10))
            },
            "github" or "ghproxy" or "ghfast" => new[]
            {
                new CheckSource("GitHub", AppInfo.LatestReleaseApiUrl, AppInfo.ReleasesUrl, TimeSpan.FromSeconds(15))
            },
            _ => new[]
            {
                new CheckSource("Gitee", AppInfo.GiteeLatestReleaseApiUrl, AppInfo.GiteeReleasesUrl, TimeSpan.FromSeconds(10)),
                new CheckSource("GitHub", AppInfo.LatestReleaseApiUrl, AppInfo.ReleasesUrl, TimeSpan.FromSeconds(15))
            }
        };

    private static bool IsPreferred(UpdateInfo candidate, UpdateInfo current)
    {
        if (candidate.HasInstaller != current.HasInstaller) return candidate.HasInstaller;
        return candidate.Version > current.Version;
    }

    private static string DescribeNetworkError(Exception ex) => ex switch
    {
        OperationCanceledException => "连接超时",
        _ => ex.Message
    };

    /// <summary>解析 Gitee / GitHub 的 Releases latest JSON（两者 assets 结构一致，兼容 attach_files）。</summary>
    private static async Task<UpdateInfo?> FetchReleaseAsync(CheckSource source, CancellationToken ct)
    {
        using var response = await Http.GetAsync(source.ApiUrl, ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            var hint = code == 403 || code == 429 ? "（API 限流）" : "";
            throw new HttpRequestException($"HTTP {code}{hint}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tag = GetString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(tag)) tag = GetString(root, "name");
        if (!TryParseVersion(tag, out var latestVersion)) return null;

        var releaseUrl = GetString(root, "html_url");
        if (string.IsNullOrWhiteSpace(releaseUrl)) releaseUrl = source.FallbackReleasesUrl;

        string? assetName = null;
        string? downloadUrl = null;
        long assetSize = 0;

        foreach (var arrayName in new[] { "assets", "attach_files" })
        {
            if (!root.TryGetProperty(arrayName, out var assets) || assets.ValueKind != JsonValueKind.Array) continue;

            // 优先选名字里带 setup 的 exe 安装包，其次任意 exe
            string? fallbackName = null;
            string? fallbackUrl = null;
            long fallbackSize = 0;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name");
                var url = GetString(asset, "browser_download_url");
                if (string.IsNullOrWhiteSpace(url)) url = GetString(asset, "download_url");
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(name)) continue;
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                var size = asset.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s) ? s : 0;
                if (name.Contains("setup", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = url;
                    assetSize = size;
                    break;
                }
                if (fallbackName == null)
                {
                    fallbackName = name;
                    fallbackUrl = url;
                    fallbackSize = size;
                }
            }
            if (assetName == null)
            {
                assetName = fallbackName;
                downloadUrl = fallbackUrl;
                assetSize = fallbackSize;
            }
            if (assetName != null) break;
        }

        var published = GetString(root, "published_at");
        if (string.IsNullOrWhiteSpace(published)) published = GetString(root, "created_at");

        return new UpdateInfo
        {
            Version = latestVersion,
            TagName = tag,
            Title = GetString(root, "name"),
            ReleaseNotes = PlainTextFromMarkdown(GetString(root, "body")),
            ReleaseUrl = releaseUrl,
            SourceName = source.Name,
            AssetName = assetName,
            DownloadUrl = downloadUrl,
            AssetSize = assetSize,
            PublishedAt = DateTimeOffset.TryParse(published, out var dt) ? dt : null
        };
    }

    private sealed record DownloadSource(string Name, string Url);

    private sealed class SlowDownloadException : IOException
    {
        public SlowDownloadException(string message) : base(message) { }
    }

    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    /// <summary>
    /// 下载安装包到临时目录。按用户选择的下载源依次尝试；自动模式下若某个源速度过慢，
    /// 会在 8 秒后自动切换到下一个镜像，而不是一直卡在低速直连上。
    /// 串行执行：避免启动自动下载与设置页手动下载同时写同一安装包文件。
    /// </summary>
    public static async Task<string> DownloadInstallerAsync(
        UpdateInfo info,
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default,
        string preferredSource = "auto")
    {
        await DownloadGate.WaitAsync(ct);
        try
        {
            return await DownloadInstallerCoreAsync(info, progress, ct, preferredSource);
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static async Task<string> DownloadInstallerCoreAsync(
        UpdateInfo info,
        IProgress<(int percent, string status)>? progress,
        CancellationToken ct,
        string preferredSource)
    {
        if (!info.HasInstaller) throw new InvalidOperationException("该版本没有可下载的安装包");

        var dir = Path.Combine(Path.GetTempPath(), "SharpCapture", "Updates");
        Directory.CreateDirectory(dir);
        var fileName = SanitizeFileName(info.AssetName ?? $"SharpCapture-setup.{info.Version.ToString(3)}.exe");
        var targetPath = Path.Combine(dir, fileName);
        var tempPath = targetPath + ".download";

        // 已经下载过且大小一致，直接复用
        if (File.Exists(targetPath) && info.AssetSize > 0 && new FileInfo(targetPath).Length == info.AssetSize)
        {
            progress?.Report((100, "安装包已下载完成"));
            return targetPath;
        }

        var sources = BuildDownloadSources(info, preferredSource);
        Exception? lastError = null;
        using var downloadHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"SharpCapture/{AppInfo.Version}");

        foreach (var source in sources)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(TimeSpan.FromMinutes(10)); // 单个源最多等 10 分钟，卡死时切下一个

            try
            {
                TryDelete(tempPath);
                progress?.Report((0, $"正在从 {source.Name} 下载…"));

                using var response = await downloadHttp.GetAsync(
                    source.Url, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? info.AssetSize;
                await using var contentStream = await response.Content.ReadAsStreamAsync(attemptCts.Token);
                await using var fileStream = new FileStream(
                    tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long totalRead = 0;
                var lastPercent = -1;
                var sw = Stopwatch.StartNew();

                while (true)
                {
                    var read = await contentStream.ReadAsync(buffer, attemptCts.Token);
                    if (read == 0) break;
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), attemptCts.Token);
                    totalRead += read;

                    var elapsed = sw.Elapsed.TotalSeconds;
                    var speed = elapsed > 0.5 ? totalRead / elapsed : 0;

                    // 自动模式：8 秒后仍低于 120KB/s，判定为低速源，换镜像重下
                    if (elapsed >= 8 && speed < 120 * 1024)
                        throw new SlowDownloadException($"{source.Name} 速度过慢");

                    var speedText = speed >= 1024 * 1024
                        ? $"{speed / 1024 / 1024:F1} MB/s"
                        : $"{speed / 1024:F0} KB/s";

                    if (totalBytes > 0)
                    {
                        var percent = (int)(totalRead * 100 / totalBytes);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress?.Report((percent,
                                $"{source.Name} {percent}%  {FormatSize(totalRead)} / {FormatSize(totalBytes)}  {speedText}"));
                        }
                    }
                    else
                    {
                        progress?.Report((-1, $"{source.Name} 已下载 {FormatSize(totalRead)}  {speedText}"));
                    }
                }

                await fileStream.FlushAsync(attemptCts.Token);
                fileStream.Close();

                var actual = new FileInfo(tempPath).Length;
                // Gitee API 不提供附件 size，此时以响应头 Content-Length 校验完整性
                var expected = totalBytes > 0 ? totalBytes : info.AssetSize;
                if (expected > 0 && actual != expected)
                    throw new IOException($"安装包不完整：期望 {FormatSize(expected)}，实际 {FormatSize(actual)}");

                File.Move(tempPath, targetPath, overwrite: true);
                progress?.Report((100, $"下载完成（来源：{source.Name}）"));
                return targetPath;
            }
            catch (SlowDownloadException ex)
            {
                lastError = ex;
                progress?.Report((-1, $"{source.Name} 速度过慢，正在切换下载源…"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDelete(tempPath);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                progress?.Report((-1, $"{source.Name} 下载失败：{ex.Message}，正在尝试下一个源…"));
            }
            finally
            {
                TryDelete(tempPath);
            }
        }

        throw new IOException("下载安装包失败：" + (lastError?.Message ?? "未知错误"));
    }

    /// <summary>启动已下载的安装包并自动安装；调用方随后应退出当前程序</summary>
    public static void RunInstaller(string installerPath)
    {
        // 安装包设置了 AppMutex，旧进程还在时会直接取消安装（静默模式下无任何提示）。
        // 因此用 PowerShell 守护进程等待 SharpCapture.exe 真正退出后再启动安装，最多等 60 秒。
        static string Ps(string s) => "'" + s.Replace("'", "''") + "'";

        var command =
            "$deadline=(Get-Date).AddSeconds(60); " +
            "while ((Get-Process SharpCapture -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }; " +
            "Start-Process -FilePath " + Ps(installerPath) + " " +
            "-ArgumentList '/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /CLOSEAPPLICATIONS'";

        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -WindowStyle Hidden -Command " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(psi);
    }

    /// <summary>比较版本号：latest 是否比 current 新（缺失段按 0 处理）</summary>
    public static bool IsNewer(Version latest, Version current)
    {
        int N(int value) => value < 0 ? 0 : value;
        var l = new Version(N(latest.Major), N(latest.Minor), N(latest.Build), N(latest.Revision));
        var c = new Version(N(current.Major), N(current.Minor), N(current.Build), N(current.Revision));
        return l > c;
    }

    private static readonly Regex VersionRegex = new(@"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.Compiled);

    /// <summary>支持 v0.2.0、0.2、v0.2.0-beta 等写法</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var m = VersionRegex.Match(text);
        if (!m.Success) return false;

        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        var build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        var revision = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0;
        version = new Version(major, minor, build, revision);
        return true;
    }

    private static IReadOnlyList<DownloadSource> BuildDownloadSources(UpdateInfo info, string preferred)
    {
        var url = info.DownloadUrl!;
        if (url.Contains("gitee.com", StringComparison.OrdinalIgnoreCase))
            return new[] { new DownloadSource("Gitee 国内源", url) };

        var direct = new DownloadSource("GitHub 直连", url);
        var isGithub = url.Contains("github.com", StringComparison.OrdinalIgnoreCase) ||
                       url.Contains("githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        if (!isGithub) return new[] { direct };

        // 双发仓库同名附件：GitHub 慢时可用 Gitee 同名附件兜底
        var giteeMirror = !string.IsNullOrWhiteSpace(info.TagName) && !string.IsNullOrWhiteSpace(info.AssetName)
            ? new DownloadSource("Gitee 国内源",
                $"{AppInfo.GiteeRepoUrl}/releases/download/{Uri.EscapeDataString(info.TagName)}/{Uri.EscapeDataString(info.AssetName)}")
            : null;

        var ghproxy = new DownloadSource("ghproxy 镜像", "https://ghproxy.net/" + url);
        var ghfast = new DownloadSource("ghfast 镜像", "https://ghfast.top/" + url);
        var ghProxyCom = new DownloadSource("gh-proxy 镜像", "https://gh-proxy.com/" + url);

        return preferred.ToLowerInvariant() switch
        {
            "gitee" => giteeMirror != null
                ? new[] { giteeMirror, direct, ghproxy }
                : new[] { direct, ghproxy },
            "github" => new[] { direct },
            "ghproxy" => new[] { ghproxy, direct, ghfast, ghProxyCom },
            "ghfast" => new[] { ghfast, direct, ghproxy, ghProxyCom },
            _ => giteeMirror != null
                ? new[] { giteeMirror, direct, ghproxy, ghfast, ghProxyCom }
                : new[] { direct, ghproxy, ghfast, ghProxyCom }
        };
    }

    /// <summary>
    /// GitHub Release 的 body 是 Markdown，而设置页用普通 TextBox 显示。
    /// 这里做一次轻量转换，避免用户看到 ## / ** 等原始符号。
    /// </summary>
    private static string PlainTextFromMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```")) continue; // 跳过代码块围栏
            if (trimmed.StartsWith('#'))
                line = trimmed.TrimStart('#', ' ');
            else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
                line = "• " + trimmed[2..];
            else if (trimmed.StartsWith("> "))
                line = trimmed[2..];

            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            line = Regex.Replace(line, @"!\[([^\]]*)\]\([^)]+\)", "$1");
            line = Regex.Replace(line, @"\[([^\]]+)\]\(([^)]+)\)", "$1 ($2)");
            sb.AppendLine(line);
        }

        return Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n").Trim();
    }

    private static string GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}
