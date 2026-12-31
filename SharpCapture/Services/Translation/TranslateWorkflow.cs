using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using SharpCapture.Services.Translation;

namespace SharpCapture.Services.Translation;

/// <summary>
/// 翻译流程编排：
/// - 单引擎路径：图像 → OCR → 切句 → 逐句翻译 → 合并（失败自动回退本地）
/// - 多引擎路径：OCR 只做一次，所有就绪引擎并行翻译，每条结果通过回调逐条推送到窗口卡片
/// - OCR 与翻译都在后台 Task 执行，不阻塞 UI
/// - LRU 缓存相同文本（键含引擎标识），避免重复翻译
/// - 每个引擎实例按 Id 缓存复用，各引擎初始化互不阻塞
/// </summary>
public sealed class TranslateWorkflow : IAsyncDisposable
{
    private readonly OcrService _ocr;
    // 多引擎并行初始化/读写：必须用线程安全集合，否则 Dictionary 并发写会损坏内部状态
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ITranslateEngine> _engines =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _engineLocks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LruCache<string, string> _cache = new(200);
    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private bool _ocrInitialized;

    // 本地模型空闲自动卸载：翻译完闲置一段时间后释放权重，把内存从 ~1.2GB 降回 ~200MB。
    // 只需一个计时器 + 时间戳，不另起线程；到点后由 EnsureEngineAsync 懒加载重新建立。
    private static readonly TimeSpan LocalIdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(30);
    private System.Threading.Timer? _idleUnloadTimer;
    private long _lastLocalUseTicks;
    private volatile bool _disposed;

    public TranslateWorkflow(
        string ocrLanguage = "ch",
        string ocrRecModel = OcrModelDownloadService.ModelKeyMobile)
    {
        _ocr = new OcrService(ocrLanguage, ocrRecModel);
        _lastLocalUseTicks = DateTime.UtcNow.Ticks;
        _idleUnloadTimer = new System.Threading.Timer(
            OnIdleUnloadCheck, null, IdleCheckInterval, IdleCheckInterval);
    }

    /// <summary>当前 OCR 引擎已加载的识别模型文件名；尚未初始化返回 null</summary>
    public string? ActiveOcrModelFileName => _ocrInitialized ? _ocr.ActiveRecModelFileName : null;

    /// <summary>本地引擎被使用前调用，刷新"最后使用时间"，推迟卸载。</summary>
    private void TouchLocalUse() =>
        System.Threading.Interlocked.Exchange(ref _lastLocalUseTicks, DateTime.UtcNow.Ticks);

    /// <summary>
    /// 定时检查：本地引擎闲置超过阈值就不再占用内存。
    /// 释放时走引擎自己的锁，等正在进行的翻译结束才 Dispose，避免误伤。
    /// 释放后从缓存移除，下次用到时 EnsureEngineAsync 会重新加载。
    /// </summary>
    private async void OnIdleUnloadCheck(object? state)
    {
        if (_disposed) return;
        try
        {
            if (DateTime.UtcNow.Ticks - System.Threading.Interlocked.Read(ref _lastLocalUseTicks)
                < LocalIdleTimeout.Ticks) return;

            if (!_engines.TryGetValue("QwenGguf", out var engine)) return;
            // 正在翻译时跳过，下一轮再检查
            if (engine is QwenGgufEngine { IsBusy: true }) return;

            // 用引擎自己的初始化锁保证与 EnsureEngineAsync 互斥
            var gate = GetEngineLock("QwenGguf");
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 双重检查：拿锁期间可能又有人用了本地引擎
                if (DateTime.UtcNow.Ticks - System.Threading.Interlocked.Read(ref _lastLocalUseTicks)
                    < LocalIdleTimeout.Ticks) return;
                if (!_engines.TryGetValue("QwenGguf", out var current)) return;
                if (current is QwenGgufEngine { IsBusy: true }) return;
                // 先从缓存摘除，使后续请求走重新加载路径；再等待在途翻译结束后释放权重
                if (_engines.TryRemove("QwenGguf", out var removed))
                    await removed.DisposeAsync().ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
        catch { /* 空闲卸载失败不影响主流程 */ }
    }

    /// <summary>OCR 是否使用中文识别器（false 时上层应提示下载中文模型）</summary>
    public bool HasChineseModel => _ocr.HasChineseModel;

    // ==================== 单引擎路径（保留原行为）====================

    /// <summary>截屏翻译主入口（单引擎）：OCR → 逐句翻译 → 合并</summary>
    public async Task<TranslateResult> TranslateImageAsync(
        Bitmap bitmap,
        string from,
        string to,
        IProgress<string>? onProgress = null,
        CancellationToken ct = default)
    {
        onProgress?.Report("正在识别图中文字…");
        var ocrText = await RecognizeTextAsync(bitmap, ct);
        if (string.IsNullOrWhiteSpace(ocrText))
            return new TranslateResult(string.Empty, string.Empty, true);

        var engineId = AppState.Config?.TranslateEngine ?? "QwenGguf";
        var sentences = SplitSentences(ocrText);
        onProgress?.Report($"识别到 {sentences.Count} 句，正在翻译…");

        var translated = new List<string>(sentences.Count);
        foreach (var sentence in sentences)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sentence))
            {
                translated.Add(sentence);
                continue;
            }
            translated.Add(await TranslateOneWithFallbackAsync(sentence, from, to, engineId, onProgress, ct));
        }

        return new TranslateResult(ocrText, string.Join(Environment.NewLine, translated), false);
    }

    /// <summary>只做 OCR（不翻译）：供截图工具栏「文字识别」按钮使用</summary>
    public async Task<OcrOnlyResult> RecognizeImageAsync(Bitmap bitmap, CancellationToken ct = default)
    {
        var text = await RecognizeTextAsync(bitmap, ct);
        return new OcrOnlyResult(text, _ocr.HasChineseModel);
    }

    /// <summary>纯文本翻译（单引擎，划词/输入翻译用，跳过 OCR）</summary>
    public async Task<string> TranslateTextAsync(
        string text, string from, string to,
        IProgress<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var engineId = AppState.Config?.TranslateEngine ?? "QwenGguf";
        return await TranslateOneWithFallbackAsync(text, from, to, engineId, onProgress, ct);
    }

    /// <summary>
    /// 单句翻译：缓存键含引擎标识；在线引擎失败时自动回退本地 GGUF，本地未就绪则抛出明确提示。
    /// </summary>
    private async Task<string> TranslateOneWithFallbackAsync(
        string text, string from, string to, string engineId,
        IProgress<string>? onProgress, CancellationToken ct)
    {
        var cacheKey = $"{engineId}|{from}->{to}:{text}";
        if (_cache.TryGet(cacheKey, out var cached)) return cached;

        string result;
        try
        {
            var engine = await EnsureEngineAsync(engineId, onProgress, ct);
            result = await engine.TranslateAsync(text, from, to, ct);
        }
        catch (Exception ex) when (IsFallbackCandidate(ex, ct))
        {
            if (IsLocal(engineId)) throw; // 本地引擎本身失败，不再回退

            onProgress?.Report("在线翻译失败，正在回退本地模型…");
            ITranslateEngine local;
            try { local = await EnsureEngineAsync("QwenGguf", onProgress, ct); }
            catch (EngineNotReadyException)
            {
                throw new InvalidOperationException(
                    "在线翻译失败，且本地模型未就绪。请检查网络，或在设置里下载本地模型。" + ex.Message);
            }
            result = await local.TranslateAsync(text, from, to, ct);
        }

        _cache.Set(cacheKey, result);
        return result;
    }

    /// <summary>哪些异常可以触发回退：网络/接口/配置类；用户主动取消不回退</summary>
    private static bool IsFallbackCandidate(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (ex is OperationCanceledException && ct.IsCancellationRequested) return false;
        return true;
    }

    // ==================== 多引擎并行路径（新增：每条结果一张卡片）====================

    /// <summary>获取所有已启用且已注册引擎的信息（供窗口按固定顺序预建卡片）</summary>
    public static IReadOnlyList<EngineInfo> GetEngineInfos()
    {
        var list = new List<EngineInfo>();
        foreach (var id in TranslateEngineFactory.AvailableIds)
        {
            if (!IsEngineEnabled(id)) continue;
            ITranslateEngine? engine = null;
            try
            {
                engine = TranslateEngineFactory.Create(id);
                if (engine == null) continue;
                list.Add(new EngineInfo(id, engine.DisplayName, engine.IsReady));
            }
            finally { if (engine != null) _ = engine.DisposeAsync(); }
        }
        return list;
    }

    /// <summary>引擎是否被用户启用（配置中未记录默认开启，兼容旧配置）</summary>
    private static bool IsEngineEnabled(string id) =>
        AppState.Config?.IsEngineEnabled(id) ?? true;

    /// <summary>截屏翻译：OCR 一次 → 所有引擎并行翻译 → 每条结果回调推送</summary>
    public async Task<MultiTranslateResult> TranslateImageAllEnginesAsync(
        Bitmap bitmap, string from, string to,
        IProgress<EngineTranslationItem>? onItem = null,
        IProgress<string>? onProgress = null,
        IProgress<string>? onSource = null,
        CancellationToken ct = default)
    {
        onProgress?.Report("正在识别图中文字…");
        var ocrText = await RecognizeTextAsync(bitmap, ct);
        // OCR 一结束就把原文推给窗口，不等各引擎翻译完（否则翻译过程中原文框一直空白）
        onSource?.Report(ocrText);
        if (string.IsNullOrWhiteSpace(ocrText))
            return new MultiTranslateResult(string.Empty, Array.Empty<EngineTranslationItem>(), true);

        var sentences = SplitSentences(ocrText);
        onProgress?.Report($"识别到 {sentences.Count} 句，正在用多个引擎翻译…");
        return await RunAllEnginesAsync(ocrText, sentences, from, to, onItem, onProgress, ct);
    }

    /// <summary>纯文本翻译：所有引擎并行翻译 → 每条结果回调推送</summary>
    public async Task<MultiTranslateResult> TranslateTextAllEnginesAsync(
        string text, string from, string to,
        IProgress<EngineTranslationItem>? onItem = null,
        IProgress<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new MultiTranslateResult(text, Array.Empty<EngineTranslationItem>(), false);

        var sentences = SplitSentences(text);
        onProgress?.Report($"识别到 {sentences.Count} 句，正在用多个引擎翻译…");
        return await RunAllEnginesAsync(text, sentences, from, to, onItem, onProgress, ct);
    }

    private async Task<MultiTranslateResult> RunAllEnginesAsync(
        string source, List<string> sentences, string from, string to,
        IProgress<EngineTranslationItem>? onItem, IProgress<string>? onProgress, CancellationToken ct)
    {
        var ids = TranslateEngineFactory.AvailableIds.Where(IsEngineEnabled).ToArray();
        var completed = new List<EngineTranslationItem>();
        var listLock = new object();

        // 每个引擎独立任务：一个引擎失败不影响其他引擎；完成一条推送一条
        var tasks = ids.Select(id => Task.Run(async () =>
        {
            var item = await TranslateOneEngineAsync(id, sentences, from, to, onProgress, ct);
            lock (listLock) completed.Add(item);
            onItem?.Report(item);
        }, ct));

        await Task.WhenAll(tasks);

        // 返回结果按引擎注册顺序排列，保证卡片顺序稳定
        var ordered = completed
            .OrderBy(x => Array.FindIndex(ids, i => i.Equals(x.EngineId, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        return new MultiTranslateResult(source, ordered, false);
    }

    /// <summary>单个引擎翻译全部句子；失败/未就绪都转成错误项，不抛出异常打断其他引擎</summary>
    private async Task<EngineTranslationItem> TranslateOneEngineAsync(
        string engineId, List<string> sentences, string from, string to,
        IProgress<string>? onProgress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var name = engineId;
        try
        {
            var engine = await EnsureEngineAsync(engineId, onProgress, ct);
            name = engine.DisplayName;

            var sb = new StringBuilder();
            foreach (var sentence in sentences)
            {
                ct.ThrowIfCancellationRequested();
                var cacheKey = $"{engineId}|{from}->{to}:{sentence}";
                string translated;
                if (_cache.TryGet(cacheKey, out var cached)) translated = cached;
                else
                {
                    translated = await engine.TranslateAsync(sentence, from, to, ct);
                    _cache.Set(cacheKey, translated);
                }
                sb.AppendLine(translated);
            }

            sw.Stop();
            return new EngineTranslationItem(engineId, name, sb.ToString().Trim(), null,
                IsLocal(engineId), sw.Elapsed, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 用户取消：交给上层处理
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new EngineTranslationItem(engineId, name, string.Empty, ex.Message,
                IsLocal(engineId), sw.Elapsed, false);
        }
    }

    // ==================== 引擎生命周期 ====================

    private static bool IsLocal(string id) => id.Equals("QwenGguf", StringComparison.OrdinalIgnoreCase);

    private SemaphoreSlim GetEngineLock(string id) =>
        _engineLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

    /// <summary>按 Id 创建并缓存引擎实例；本地模型初始化较重，只做一次。未就绪抛 EngineNotReadyException。</summary>
    private async Task<ITranslateEngine> EnsureEngineAsync(string id, IProgress<string>? progress, CancellationToken ct)
    {
        // 每次取用本地引擎都刷新时间戳，空闲卸载计时从最后一次实际使用算起
        if (IsLocal(id)) TouchLocalUse();
        if (_engines.TryGetValue(id, out var existing)) return existing;

        var gate = GetEngineLock(id);
        await gate.WaitAsync(ct);
        try
        {
            if (_engines.TryGetValue(id, out existing)) return existing;

            var engine = TranslateEngineFactory.Create(id)
                ?? throw new InvalidOperationException($"未注册的翻译引擎：{id}");
            if (!engine.IsReady)
            {
                var hint = IsLocal(id)
                    ? "本地模型未下载，请在设置里下载后重试"
                    : "尚未配置接口地址或密钥，请在设置里填写";
                await engine.DisposeAsync();
                throw new EngineNotReadyException(id, hint);
            }

            try
            {
                await engine.InitializeAsync(progress, ct);
            }
            catch
            {
                // 初始化失败（例如本地模型加载中途抛异常）时释放已分配的原生资源，
                // 避免 engine 既不进缓存也无人 Dispose 造成内存泄漏
                try { await engine.DisposeAsync(); } catch { /* 释放失败不掩盖原始异常 */ }
                throw;
            }
            _engines[id] = engine;
            return engine;
        }
        finally { gate.Release(); }
    }

    /// <summary>OCR 串行化：初始化与识别都不能并发（RapidOcrNet 内部状态非线程安全）</summary>
    private async Task<string> RecognizeTextAsync(Bitmap bitmap, CancellationToken ct)
    {
        await _ocrLock.WaitAsync(ct);
        try
        {
            if (!_ocrInitialized)
            {
                await Task.Run(() => _ocr.Initialize(), ct);
                _ocrInitialized = true;
            }
            return await Task.Run(() => _ocr.Recognize(bitmap).Text, ct);
        }
        finally
        {
            _ocrLock.Release();
        }
    }

    /// <summary>识别位图并返回带坐标的文本行（供贴图叠加可选文字层；与 OCR 主流程共用初始化锁）。</summary>
    public async Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(Bitmap bitmap, CancellationToken ct = default)
    {
        await _ocrLock.WaitAsync(ct);
        try
        {
            if (!_ocrInitialized)
            {
                await Task.Run(() => _ocr.Initialize(), ct);
                _ocrInitialized = true;
            }
            return await Task.Run(() => _ocr.RecognizeLines(bitmap), ct);
        }
        finally
        {
            _ocrLock.Release();
        }
    }

    /// <summary>按标点切句，保留换行。切句避免长句超出模型上下文。</summary>
    internal static List<string> SplitSentences(string text)
    {
        var result = new List<string>();
        var current = new StringBuilder();

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            current.Append(ch);

            var isBreak = false;
            if (ch is '\n' or '。' or '！' or '？')
            {
                isBreak = true;
            }
            else if (ch is '.' or '!' or '?')
            {
                // 西文句末标点仅在其后是空白/行尾时切分：避免把小数 3.14、域名 a.b.com、省略号等切碎
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                isBreak = next == '\0' || char.IsWhiteSpace(next);
            }

            if (isBreak)
            {
                var s = current.ToString().Trim();
                if (s.Length > 0) result.Add(s);
                current.Clear();
            }
        }
        if (current.Length > 0)
        {
            var s = current.ToString().Trim();
            if (s.Length > 0) result.Add(s);
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _idleUnloadTimer?.Dispose();
        _idleUnloadTimer = null;
        foreach (var engine in _engines.Values)
        {
            try { await engine.DisposeAsync(); } catch { /* 释放失败不影响关闭 */ }
        }
        _engines.Clear();
        foreach (var gate in _engineLocks.Values) gate.Dispose();
        _engineLocks.Clear();
        _ocr.Dispose();
        _ocrLock.Dispose();
    }
}

/// <summary>引擎未就绪（本地模型未下载 / 在线未配置密钥）</summary>
public sealed class EngineNotReadyException : Exception
{
    public string EngineId { get; }
    public EngineNotReadyException(string engineId, string message) : base(message) => EngineId = engineId;
}

/// <summary>引擎简要信息，供窗口预建卡片</summary>
public sealed record EngineInfo(string Id, string DisplayName, bool IsReady);

/// <summary>单个引擎的一条翻译结果（成功或失败）</summary>
public sealed record EngineTranslationItem(
    string EngineId,
    string EngineDisplayName,
    string Text,
    string? Error,
    bool IsLocal,
    TimeSpan Elapsed,
    bool Success);

/// <summary>多引擎聚合结果：原文 + 各引擎结果</summary>
public sealed record MultiTranslateResult(
    string Source,
    IReadOnlyList<EngineTranslationItem> Items,
    bool NoTextFound);

/// <summary>纯 OCR 结果：识别文本 + 是否加载了中文识别器</summary>
public sealed record OcrOnlyResult(string Text, bool HasChineseModel);

/// <summary>单引擎翻译结果：原文、译文、是否无文字</summary>
public sealed record TranslateResult(string Source, string Translated, bool NoTextFound);

/// <summary>简易 LRU 缓存（线程安全）</summary>
internal sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly LinkedList<TKey> _order = new();
    private readonly Dictionary<TKey, LinkedListNode<TKey>> _map;
    private readonly Dictionary<TKey, TValue> _values;
    private readonly object _lock = new();

    public LruCache(int capacity)
    {
        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<TKey>>(capacity);
        _values = new Dictionary<TKey, TValue>(capacity);
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddLast(node);
                value = _values[key];
                return true;
            }
            value = default!;
            return false;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                node = _order.AddLast(key);
                _map[key] = node;
                _values[key] = value;
                return;
            }

            var newNode = _order.AddLast(key);
            _map.Add(key, newNode);
            _values[key] = value;

            if (_order.Count > _capacity)
            {
                var oldest = _order.First!;
                _order.RemoveFirst();
                _map.Remove(oldest.Value);
                _values.Remove(oldest.Value);
            }
        }
    }
}
