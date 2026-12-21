# 锐截 SharpCapture 复盘：翻译源集体失效后，更换了 3 个免费接口

> 本文是「锐截 SharpCapture」开发复盘系列的第一篇。工具本身是一款免费的 Windows 截图 · OCR · 多引擎翻译软件，功能介绍见另一篇《截图即翻译》。这篇只讲一件事：**某天翻译功能突然全挂，我是怎么定位、换源、并让它在架构上再也不怕挂的。**

---

## 一、事故现场：翻译卡片突然全红了

SharpCapture 的核心玩法是多引擎翻译——框选一段外文，OCR 识别后同时发给几个引擎，每张卡片各出一个结果，用户挑最准的用。

某天开始，翻译结果里微软那张卡片一直报「获取翻译令牌失败 HTTP 404」，谷歌那张一直转圈最后超时。如果你不选本地模型，界面上几乎全是失败卡片——一个截图翻译工具，翻译功能等于废了一半。

![翻译源失效现场：微软 404、谷歌超时，只有本地模型成功](配图/配图1-翻译失败卡片现场.png)

第一反应是"接口抽风，等等就好"。但连着几天都这样，说明不是临时故障，是**上游真的变了**。

## 二、逐个定位：三家的死法各不相同

我没有急着改代码，而是先把每个引擎单独拎出来打请求，看真实返回。这一步很关键——**猜原因会浪费时间，看响应才能定位。**

### 微软：端点下线，不是限流

旧实现是先请求：

```
GET https://edge.microsoft.com/translate/auth
```

拿一个令牌，再带着令牌调翻译接口。这个 `auth` 端点从 **2026-07-30 起固定返回 404**——微软把它下线了。

所以报"获取翻译令牌失败"根本不是令牌解析错了，而是令牌这一步在协议层面已经不存在了。这种错误如果只看上层提示，很容易往"密钥 / 网络"方向查，白费功夫。

### 谷歌：国内网络不可达

`translate.googleapis.com` 的 `gtx` 端点在国内普遍连不上，超时。这个不是代码问题，是网络环境问题——**再正确的实现，包到不了就是到不了**。

### 小结

一个是协议变了，一个是网络到不了。两类问题，处理方式完全不同：前者要改实现，后者要换源。

## 三、选源：我试了一圈，淘汰了四个

我定了三条硬标准：**免费、免密钥、国内可直连**。然后逐一试：

| 候选                  | 结果            | 取舍            |
| ------------------- | ------------- | ------------- |
| 腾讯 transmart        | HTTP 502      | 淘汰，服务不稳定      |
| Yandex v1           | HTTP 410 Gone | 淘汰，接口已废弃      |
| LibreTranslate      | HTTP 403      | 淘汰，公共实例限制匿名调用 |
| 谷歌 gtx              | 超时            | 淘汰，国内不可达      |
| 微软新端点               | 200 ✅         | 采用            |
| B 站 Index-Translate | 200 ✅         | 采用            |
| MyMemory            | 200 ✅         | 采用            |

最终留下三个。这段试错没什么捷径，就是逐个发请求看状态码——但**这恰恰是最值得写下来的部分**：网上很多"免费翻译接口"清单是几年前的，照抄会踩一地坑。接口可用性必须以当下实测为准。

## 四、实施：三个源，三种接法

留下来的三家，协议风格完全不同，各有各的坑。

### 1. 微软新端点：改协议，去掉令牌

新端点是 `POST`，**直接传 JSON 字符串数组，不需要令牌**：

```csharp
private const string TranslateUrl =
    "https://edge.microsoft.com/translate/translatetext?from={0}&to={1}&isEnterpriseClient=false";

var body = JsonSerializer.Serialize(new[] { text });   // 注意：是数组，不是对象
using var req = new HttpRequestMessage(HttpMethod.Post, url)
{
    Content = new StringContent(body, Encoding.UTF8, "application/json")
};
req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
```

两个细节决定成败：

- **body 必须是字符串数组** `["要翻译的文本"]`，不是常见的 `{"text": "..."}`。传错格式照样报错，但不告诉你错在哪。
- **必须带浏览器 User-Agent**。这个端点面向 Edge 浏览器内部调用，不带 UA 会被拒。

改动很小——删掉取令牌那一整段，换成直接 POST。但删掉的是这次故障的根因。

### 2. B 站 Index-Translate：OpenAI 兼容，但要关思考

B 站这个源是 2026 年上线的 `Index-Translate-35B-A3B`，OpenAI 兼容接口，免注册免 Key，国内直连，实测**翻译质量在几个免费源里最好**。

接法就是标准的 chat completions，但有个坑：它默认可能开启思考模式，一旦开启，`content` 里返回的是 `＜think＞…＜/think＞思考过程`，**译文会被挤掉或直接为空**。

所以请求里必须显式关掉：

```csharp
var body = JsonSerializer.Serialize(new
{
    model = "Index-Translate-35B-A3B",
    messages = new[] { new { role = "user", content = prompt } },
    temperature = 0,
    chat_template_kwargs = new { enable_thinking = false }   // 关键
});
```

光关还不够，我在解析时又加了一道防御——万一上游还是返回了思考内容，把它剥掉：

```csharp
var tag = result.IndexOf("＜/think＞", StringComparison.OrdinalIgnoreCase);
if (tag >= 0) result = result[(tag + 8)..].Trim();
if (string.IsNullOrWhiteSpace(result))
    throw new InvalidOperationException("译文为空（可能被思考内容占用）");
```

**外部接口永远不要只信它的"应该会"，要在自己的边界上兜底。**

### 3. MyMemory：500 字节上限，得自己分块

MyMemory 是官方公开 API，免密钥，稳定。但它有个硬限制：**单次请求的 `q` 上限 500 UTF-8 字节**。中文一个字 3 字节，一段稍长的文字就超了。

我的做法是**按 UTF-8 字节切块，逐块翻译再拼接**。注意是按字节算，不是按字符数算——这是很多人踩的坑：

```csharp
private const int MaxBytesPerChunk = 450; // 留 50 字节余量

private static List<string> SplitByBytes(string text, int limit)
{
    var result = new List<string>();
    var current = new StringBuilder();
    var bytes = 0;
    foreach (var c in text)
    {
        var size = Encoding.UTF8.GetByteCount(new[] { c });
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
```

留 50 字节余量是因为 URL 编码后还会膨胀——**上限要用保守值，别贴着标称值跑**。

## 五、架构层面：一个引擎挂了，不能拖垮全部

接好三个源之后，更重要的工作是让它们**在架构上彼此隔离**。SharpCapture 是多引擎并行的，这里的并发设计有几个点值得说。

### 一个引擎失败，不影响其他引擎

每个引擎跑在独立的 `Task` 里，失败不抛异常打断全局，而是转成一张"错误卡片"：

```csharp
var tasks = ids.Select(id => Task.Run(async () =>
{
    var item = await TranslateOneEngineAsync(id, sentences, from, to, ...);
    lock (listLock) completed.Add(item);
    onItem?.Report(item);          // 完成一条推送一条，卡片逐个亮起
}, ct));
await Task.WhenAll(tasks);
```

在 `TranslateOneEngineAsync` 内部，所有异常都被捕获并封装进结果对象：

```csharp
catch (Exception ex)
{
    sw.Stop();
    return new EngineTranslationItem(engineId, name, string.Empty, ex.Message, ..., false);
}
```

这样微软 404 的时候，B 站和 MyMemory 的卡片照样正常出结果。**用户看到的是"这个源挂了"，不是"整个功能崩了"。**

> 🖼️ **【配图位置】修复后多引擎全部正常出结果的对比图**（Ctrl+V 粘贴）

### 并发集合：一个真实的数据损坏坑

早期版本用普通 `Dictionary` 缓存引擎实例，并行初始化时偶尔抛异常、状态错乱。原因是 **`Dictionary` 不支持并发写**，多个线程同时写会破坏内部结构。

换成 `ConcurrentDictionary`，再给每个引擎配一把 `SemaphoreSlim` 保证"单个引擎只初始化一次"：

```csharp
private readonly ConcurrentDictionary<string, ITranslateEngine> _engines = new(...);
private readonly ConcurrentDictionary<string, SemaphoreSlim> _engineLocks = new(...);

private async Task<ITranslateEngine> EnsureEngineAsync(string id, ...)
{
    if (_engines.TryGetValue(id, out var existing)) return existing;
    var gate = GetEngineLock(id);
    await gate.WaitAsync(ct);
    try
    {
        if (_engines.TryGetValue(id, out existing)) return existing;   // 双重检查
        var engine = TranslateEngineFactory.Create(id) ...;
        await engine.InitializeAsync(progress, ct);
        _engines[id] = engine;
        return engine;
    }
    finally { gate.Release(); }
}
```

顺带一提：OCR 那一步反而是**串行**的——RapidOcrNet 内部状态不是线程安全的，所以加了 `_ocrLock`。**哪些能并行、哪些必须串行，取决于依赖库的实现，不是凭感觉。**

### HttpClient 单例复用

HTTP 客户端如果每次 new 一个，短时间大量请求会导致 TCP 端口耗尽（TIME_WAIT 堆积）。所以用带锁的静态单例，按"是否走代理"分开缓存，超时时间统一钳制在 5~120 秒：

```csharp
var seconds = Math.Clamp(OnlineConfig.TimeoutSeconds, 5, 120);
var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(seconds) };
```

### 在线失败，自动回退本地

单引擎路径上还有一层兜底：在线引擎失败时，自动回退到本地 Qwen 模型；本地模型没下载，就给出明确提示而不是静默失败：

```csharp
catch (Exception ex) when (IsFallbackCandidate(ex, ct))
{
    if (IsLocal(engineId)) throw;
    onProgress?.Report("在线翻译失败，正在回退本地模型…");
    var local = await EnsureEngineAsync("QwenGguf", ...);
    result = await local.TranslateAsync(text, from, to, ct);
}
```

## 六、验证：用真实代码跑探针，不靠肉眼

改完不能只看编译过没过。我写了个独立探针，把三个引擎的真实代码文件编译进去，实测同一句话的中译英：

| 引擎                  | 实测结果                            |
| ------------------- | ------------------------------- |
| 微软新端点               | `Hello world, this is a test.`  |
| B 站 Index-Translate | `Hello world, this is a test.`  |
| MyMemory            | `Hello, world. This is a test.` |

三家都成功，结果略有差异但都正确——这正是"多引擎展示"的意义：**让用户自己挑，而不是替用户决定哪个对。**

另外还专门验证了一个容易误判的现象：翻译**代码标识符**（如 `System.CodeDom.`）时，不同引擎行为不一致——有的原样返回，有的把 `System` 翻成"系统"。这不是接口故障，是文本本身不是自然语言。**判断接口是否正常，要用完整句子试，别拿代码或缩写下结论。**

`dotnet build --no-incremental` 全程 0 错误 0 警告，启动冒烟测试进程存活、日志无异常。

## 七、沉淀下来的几条经验

1. **免费在线接口的清单会过期，必须以实测为准。** 网上抄来的端点，先发个请求看状态码再写进代码。
2. **先定位再动手。** 微软是协议变更（改实现），谷歌是网络不可达（换源），不区分就会用错药。
3. **外部接口的边界上永远做防御。** B 站的思考模式、MyMemory 的字节上限，都是"文档说了但你还得自己兜底"的典型。
4. **并行要设计隔离。** 一个源挂了不能拖垮全部；并发集合、逐引擎锁、错误卡片，缺一不可。
5. **用本地模型做兜底。** 在线源再怎么换都有失效的一天，本地引擎是最后的确定性。这也是我做这个工具时一开始就保留本地能力的原因。

---

## 写在最后

上面这些改动，都落在 SharpCapture v0.1.3 里了。如果你读完想起自己项目里某个"接口突然就不能用了"的下午，那这篇就没有白写——**免费接口会变，但定位问题、隔离风险、留好本地兜底的思路不会过期。**

工具本身完全开源免费，MIT 协议，Windows 10 / 11（x64）可用。想试的话：

- 源码与下载：[github.com/zhusong0912/SharpCapture](https://github.com/zhusong0912/SharpCapture)
- 交流群：[点击加入](https://qm.qq.com/q/fdt9aXpTSE)

下一篇准备拆开讲**滚动长截图是怎么做的**——鼠标钩子 + 逐帧拼接，以及"为什么我最后选择了手动滚轮而不是自动滚动"。

---

> 📌 **发布前检查**
>
> 1. 配图 2 处：①第一节的失败卡片现场图（本地路径，发 CSDN 时需 Ctrl+V 重传）②第五节标注的"修复后成功对比图"，按位置粘贴
> 2. QQ 群链接已是真实地址，无需替换
> 3. 代码块在 CSDN 编辑器可直接粘贴；注意把 `＜think＞` 处的全角尖括号按需调整为实际标签
> 4. **分工**：软件推广用另一篇《截图即翻译》，本篇只讲技术复盘，两篇零重复
> 5. 同一篇改个开头结尾同步到掘金，开发者社区对这类复盘接受度更高
