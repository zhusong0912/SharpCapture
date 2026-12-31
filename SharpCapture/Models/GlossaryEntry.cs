namespace SharpCapture.Models;

/// <summary>术语表条目：把 Source 按 Target 的译法输出（如 "SharpCapture" → "锐截"）。</summary>
public sealed class GlossaryEntry
{
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;

    public string DisplayText => $"{Source} → {Target}";
}
