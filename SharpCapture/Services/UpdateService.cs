using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpCapture.Services;

/// <summary>一次远程更新的信息（来自 GitHub Releases latest）</summary>
public sealed class UpdateInfo
{
    public required Version Version { get; init; }
    public string VersionText => AppInfo.FormatVersion(Version);
    public string TagName { get; init; } = "";
    public string Title { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string ReleaseUrl { get; init; } = "";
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
/// 远程更新服务：读取 GitHub Releases 最新版本、比较版本号、下载安装包并启动安装。
/// 不依赖第三方库；网络受限时下载会自动尝试 GitHub 镜像。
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

    /// <summary>检查 GitHub 上是否有比当前程序更新的正式版本</summary>
    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(AppInfo.LatestReleaseApiUrl, ct);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                var hint = code == 403 || code == 429
                    ? "GitHub API 请求过于频繁，请稍后再试"
                    : $"GitHub 返回 HTTP {code}";
                return UpdateCheckResult.Fail($"检查更新失败：{hint}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tag = GetString(root, "tag_name");
            if (string.IsNullOrWhiteSpace(tag)) tag = GetString(root, "name");
            if (!TryParseVersion(tag, out var latestVersion))
                return UpdateCheckResult.Fail($"检查更新失败：无法解析版本号「{tag}」");

            var releaseUrl = GetString(root, "html_url");
            if (string.IsNullOrWhiteSpace(releaseUrl)) releaseUrl = AppInfo.ReleasesUrl;

            string? assetName = null;
            string? downloadUrl = null;
            long assetSize = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // 优先选名字里带 setup 的 exe 安装包，其次任意 exe
                string? fallbackName = null;
                string? fallbackUrl = null;
                long fallbackSize = 0;
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = GetString(asset, "name");
                    var url = GetString(asset, "browser_download_url");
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
            }

            var info = new UpdateInfo
            {
                Version = latestVersion,
                TagName = tag ?? "",
                Title = GetString(root, "name"),
                ReleaseNotes = PlainTextFromMarkdown(GetString(root, "body")),
                ReleaseUrl = releaseUrl,
                AssetName = assetName,
                DownloadUrl = downloadUrl,
                AssetSize = assetSize,
                PublishedAt = DateTimeOffset.TryParse(GetString(root, "published_at"), out var dt) ? dt : null
            };

            if (!IsNewer(latestVersion, AppInfo.Version))
                return UpdateCheckResult.UpToDate($"当前已是最新版本（{AppInfo.VersionText}）");

            return UpdateCheckResult.Available(info, $"发现新版本 {info.VersionText}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return UpdateCheckResult.Fail("已取消检查更新");
        }
        catch (TaskCanceledException)
        {
            return UpdateCheckResult.Fail("检查更新失败：连接超时，请检查网络或代理");
        }
        catch (HttpRequestException ex)
        {
            return UpdateCheckResult.Fail($"检查更新失败：无法连接 GitHub（{ex.Message}）");
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Fail("检查更新失败：" + ex.Message);
        }
    }

    private sealed record DownloadSource(string Name, string Url);

    private sealed class SlowDownloadException : IOException
    {
        public SlowDownloadException(string message) : base(message) { }
    }

    /// <summary>
    /// 下载安装包到临时目录。按用户选择的下载源依次尝试；自动模式下若某个源速度过慢，
    /// 会在 8 秒后自动切换到下一个镜像，而不是一直卡在低速直连上。
    /// </summary>
    public static async Task<string> DownloadInstallerAsync(
        UpdateInfo info,
        IProgress<(int percent, string status)>? progress = null,
        CancellationToken ct = default,
        string preferredSource = "auto")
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

        var sources = BuildDownloadSources(info.DownloadUrl!, preferredSource);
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
                if (info.AssetSize > 0 && actual != info.AssetSize)
                    throw new IOException($"安装包不完整：期望 {FormatSize(info.AssetSize)}，实际 {FormatSize(actual)}");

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

    private static IReadOnlyList<DownloadSource> BuildDownloadSources(string url, string preferred)
    {
        var direct = new DownloadSource("GitHub 直连", url);
        var isGithub = url.Contains("github.com", StringComparison.OrdinalIgnoreCase) ||
                       url.Contains("githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        if (!isGithub) return new[] { direct };

        var ghproxy = new DownloadSource("ghproxy 镜像", "https://ghproxy.net/" + url);
        var ghfast = new DownloadSource("ghfast 镜像", "https://ghfast.top/" + url);

        return preferred.ToLowerInvariant() switch
        {
            "github" => new[] { direct },
            "ghproxy" => new[] { ghproxy, direct, ghfast },
            "ghfast" => new[] { ghfast, direct, ghproxy },
            _ => new[] { direct, ghproxy, ghfast } // auto：直连慢则自动换镜像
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
