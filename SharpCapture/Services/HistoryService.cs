using System.IO;
using System.Text.Json;

namespace SharpCapture.Services;

/// <summary>翻译 / OCR 历史记录条目（P0-1）。</summary>
public sealed class HistoryRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>translate = 翻译历史；ocr = 识别历史</summary>
    public string Kind { get; set; } = "translate";
    public string SourceText { get; set; } = string.Empty;
    public string TargetText { get; set; } = string.Empty;
    public string Engine { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = string.Empty;
    public string TargetLanguage { get; set; } = string.Empty;
    public DateTime Time { get; set; } = DateTime.Now;
    public bool Favorite { get; set; }

    public string DisplayTime => Favorite ? $"★ {Time:MM-dd HH:mm}" : Time.ToString("MM-dd HH:mm");
    public string KindText => Kind == "ocr" ? "OCR" : "翻译";
    public string Snippet
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(TargetText) ? SourceText : TargetText;
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 60 ? text : text[..60] + "…";
        }
    }
}

/// <summary>
/// 翻译 / OCR 历史与收藏（P0-1）：独立 JSON 存到数据目录 history.json，
/// 上限由配置 HistoryMaxCount 控制，超出时优先淘汰最旧的未收藏记录。
/// </summary>
public static class HistoryService
{
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static string FilePath => Path.Combine(ConfigService.GetDataDirectory(), "history.json");

    /// <summary>读取全部历史（文件损坏时返回空表并备份）</summary>
    public static List<HistoryRecord> LoadAll()
    {
        lock (Lock)
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<HistoryRecord>();
                var json = File.ReadAllText(FilePath);
                var list = JsonSerializer.Deserialize<List<HistoryRecord>>(json, JsonOptions);
                return list ?? new List<HistoryRecord>();
            }
            catch
            {
                try { File.Copy(FilePath, FilePath + ".bak", overwrite: true); } catch { }
                return new List<HistoryRecord>();
            }
        }
    }

    /// <summary>原子写入全部历史</summary>
    public static void SaveAll(IEnumerable<HistoryRecord> records)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(ConfigService.GetDataDirectory());
                var list = records.ToList();
                var json = JsonSerializer.Serialize(list, JsonOptions);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch
            {
                // 历史写入失败不影响翻译/OCR 主流程
            }
        }
    }

    /// <summary>写入一条记录（受配置 SaveHistory 控制，并按上限修剪）；返回新增记录或 null</summary>
    public static HistoryRecord? Add(string kind, string source, string target,
        string engine = "", string from = "", string to = "")
    {
        var cfg = AppState.Config;
        if (cfg != null && !cfg.SaveHistory) return null;
        if (string.IsNullOrWhiteSpace(source)) return null;

        var record = new HistoryRecord
        {
            Kind = kind,
            SourceText = source.Trim(),
            TargetText = target?.Trim() ?? string.Empty,
            Engine = engine ?? string.Empty,
            SourceLanguage = from ?? string.Empty,
            TargetLanguage = to ?? string.Empty,
            Time = DateTime.Now
        };

        var list = LoadAll();
        list.Insert(0, record);
        var max = Math.Clamp(cfg?.HistoryMaxCount ?? 200, 20, 5000);
        Trim(list, max);
        SaveAll(list);
        return record;
    }

    public static bool ToggleFavorite(string id)
    {
        var list = LoadAll();
        var item = list.FirstOrDefault(r => r.Id == id);
        if (item == null) return false;
        item.Favorite = !item.Favorite;
        SaveAll(list);
        return true;
    }

    public static bool Remove(string id)
    {
        var list = LoadAll();
        var removed = list.RemoveAll(r => r.Id == id) > 0;
        if (removed) SaveAll(list);
        return removed;
    }

    /// <summary>清空历史；keepFavorites=true 时保留收藏</summary>
    public static void Clear(bool keepFavorites)
    {
        var list = LoadAll();
        if (keepFavorites) list.RemoveAll(r => !r.Favorite);
        else list.Clear();
        SaveAll(list);
    }

    /// <summary>按上限修剪：超过上限时从最旧的非收藏记录开始删除</summary>
    public static void Trim(List<HistoryRecord> list, int max)
    {
        var limit = Math.Clamp(max, 20, 5000);
        var index = list.Count - 1;
        while (list.Count > limit && index >= 0)
        {
            if (!list[index].Favorite)
            {
                list.RemoveAt(index);
                index = Math.Min(index - 1, list.Count - 1);
            }
            else
            {
                index--;
            }
            if (index < 0) break;
        }
        // 收藏过多时仍强制裁剪到上限，避免无限增长
        if (list.Count > limit) list.RemoveRange(limit, list.Count - limit);
    }
}
