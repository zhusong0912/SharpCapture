using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SharpCapture.Services.Translation;

/// <summary>
/// LLamaSharp 0.30 的原生库引导：
/// 该包只提供 netstandard2.0 / net10.0 两个目标，本程序基于 net8.0，实际引用的是 netstandard2.0 版本，
/// 它不会自动去 runtimes\win-x64\native\{avx2,...} 下定位原生 DLL，导致 NativeLibrary 类型初始化失败
/// （“The type initializer for 'LLama.Native.NativeLibrary' threw an exception”）。
/// 解决：启动时按当前 CPU 支持的指令集，把对应版本的原生 DLL 复制到 exe 同目录，DllImport 即可正常加载。
/// </summary>
public static class LlamaNativeBootstrap
{
    private static readonly object Lock = new();
    private static bool _done;

    private static readonly string[] Files =
    {
        "ggml-base.dll", "ggml-cpu.dll", "ggml.dll", "llama.dll", "mtmd.dll"
    };

    public static void EnsureInitialized()
    {
        lock (Lock)
        {
            if (_done) return;
            _done = true;

            try
            {
                var baseDir = AppContext.BaseDirectory;
                if (File.Exists(Path.Combine(baseDir, "llama.dll"))) return; // 已就位

                var nativeRoot = Path.Combine(baseDir, "runtimes", "win-x64", "native");
                foreach (var level in GetAvxLevelsByPriority())
                {
                    var dir = Path.Combine(nativeRoot, level);
                    if (!Files.All(f => File.Exists(Path.Combine(dir, f)))) continue;

                    foreach (var file in Files)
                    {
                        var src = Path.Combine(dir, file);
                        var dst = Path.Combine(baseDir, file);
                        try { File.Copy(src, dst, overwrite: true); } catch { /* 单个失败让加载报原始错误 */ }
                    }
                    return;
                }
            }
            catch
            {
                // 引导失败不在此处抛，交给 LLamaSharp 抛出原始错误信息
            }
        }
    }

    private static string[] GetAvxLevelsByPriority()
    {
        if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported)
            return new[] { "avx512", "avx2", "avx", "noavx" };
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            return new[] { "avx2", "avx", "noavx" };
        if (System.Runtime.Intrinsics.X86.Avx.IsSupported)
            return new[] { "avx", "noavx" };
        return new[] { "noavx" };
    }

    /// <summary>路径是否全部为 ASCII 字符（llama.cpp 在 Windows 用窄字符 fopen，中文路径会打不开）</summary>
    public static bool IsAscii(string text)
    {
        foreach (var ch in text)
        {
            if (ch > 0x7F) return false;
        }
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// 为非 ASCII 文件名的模型在同目录创建/复用一个 ASCII 名称的硬链接（不占额外空间），
    /// 返回 ASCII 文件名；失败时回退为复制。仅用于模型文件名本身含中文等场景。
    /// </summary>
    public static string EnsureAsciiFileName(string modelPath)
    {
        var fileName = Path.GetFileName(modelPath);
        if (IsAscii(fileName)) return fileName;

        var dir = Path.GetDirectoryName(modelPath)!;
        // 简单稳定的哈希，避免重名
        uint hash = 2166136261;
        foreach (var ch in fileName)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        var asciiName = $"sc-model-{hash:x8}.gguf";
        var linkPath = Path.Combine(dir, asciiName);
        if (File.Exists(linkPath))
        {
            try
            {
                if (new FileInfo(linkPath).Length == new FileInfo(modelPath).Length)
                    return asciiName;
            }
            catch { /* fallthrough */ }
        }

        try
        {
            if (File.Exists(linkPath)) File.Delete(linkPath);
            if (CreateHardLinkW(linkPath, modelPath, IntPtr.Zero))
                return asciiName;
        }
        catch { /* fallthrough */ }

        // 硬链接失败（例如文件系统不支持）：退回复制
        try { File.Copy(modelPath, linkPath, overwrite: true); } catch { /* 让后续加载报原始错误 */ }
        return asciiName;
    }
}
