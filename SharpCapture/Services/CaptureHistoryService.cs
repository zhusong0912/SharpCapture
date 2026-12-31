using System.IO;
using System.Text.Json;

namespace SharpCapture.Services;

/// <summary>最近截图条目（P0-4）：图片文件 + 尺寸/时间等元数据。</summary>
public sealed class CaptureHistoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = string.Empty;
    public DateTime Time { get; set; } = DateTime.Now;
    public int Width { get; set; }
    public int Height { get; set; }

    public string DisplayText => $"{Time:MM-dd HH:mm:ss} · {Width}×{Height}";
}

/// <summary>
/// 最近截图历史（P0-4）：截图完成后把 PNG 写入数据目录 CaptureHistory，
/// 环形保留最近 CaptureHistoryMaxCount 张（默认 50），供重新复制 / 贴图 / 识别文字。
/// </summary>
public static class CaptureHistoryService
{
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static string Dir => Path.Combine(ConfigService.GetDataDirectory(), "CaptureHistory");
    private static string IndexPath => Path.Combine(Dir, "index.json");

    public static List<CaptureHistoryItem> LoadAll()
    {
        lock (Lock)
        {
            try
            {
                if (!File.Exists(IndexPath)) return new List<CaptureHistoryItem>();
                var json = File.ReadAllText(IndexPath);
                return JsonSerializer.Deserialize<List<CaptureHistoryItem>>(json, JsonOptions)
                    ?? new List<CaptureHistoryItem>();
            }
            catch
            {
                return new List<CaptureHistoryItem>();
            }
        }
    }

    private static void SaveIndex(List<CaptureHistoryItem> list)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(list, JsonOptions);
            var tmp = IndexPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, IndexPath, overwrite: true);
        }
        catch
        {
            // 索引写入失败不影响截图主流程
        }
    }

    /// <summary>写入一张截图到历史（受配置开关与上限控制）；返回条目或 null</summary>
    public static CaptureHistoryItem? Add(System.Drawing.Bitmap bitmap)
    {
        var cfg = AppState.Config;
        if (cfg != null && !cfg.SaveCaptureHistory) return null;
        if (bitmap == null) return null;

        try
        {
            Directory.CreateDirectory(Dir);
            var item = new CaptureHistoryItem
            {
                FileName = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.png",
                Time = DateTime.Now,
                Width = bitmap.Width,
                Height = bitmap.Height
            };
            var path = Path.Combine(Dir, item.FileName);
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var list = LoadAll();
            list.Insert(0, item);
            var max = Math.Clamp(cfg?.CaptureHistoryMaxCount ?? 50, 5, 500);
            Trim(list, max);
            SaveIndex(list);
            return item;
        }
        catch
        {
            return null;
        }
    }

    private static void Trim(List<CaptureHistoryItem> list, int max)
    {
        while (list.Count > max)
        {
            var last = list[^1];
            list.RemoveAt(list.Count - 1);
            try { File.Delete(Path.Combine(Dir, last.FileName)); } catch { /* 删除失败忽略 */ }
        }
    }

    public static bool Delete(string id)
    {
        lock (Lock)
        {
            var list = LoadAll();
            var item = list.FirstOrDefault(i => i.Id == id);
            if (item == null) return false;
            list.Remove(item);
            try { File.Delete(Path.Combine(Dir, item.FileName)); } catch { /* 忽略 */ }
            SaveIndex(list);
            return true;
        }
    }

    public static void Clear()
    {
        lock (Lock)
        {
            var list = LoadAll();
            foreach (var item in list)
            {
                try { File.Delete(Path.Combine(Dir, item.FileName)); } catch { /* 忽略 */ }
            }
            SaveIndex(new List<CaptureHistoryItem>());
        }
    }

    public static string GetFilePath(CaptureHistoryItem item) => Path.Combine(Dir, item.FileName);

    /// <summary>读取历史图片；文件丢失返回 null</summary>
    public static System.Drawing.Bitmap? LoadImage(CaptureHistoryItem item)
    {
        try
        {
            var path = GetFilePath(item);
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            return new System.Drawing.Bitmap(fs);
        }
        catch
        {
            return null;
        }
    }

    public static string GetHistoryDirectory() => Dir;
}
