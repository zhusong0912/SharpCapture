# 手动下载 SharpCapture 的本地翻译模型（优先 aria2 多线程，失败回退 curl 断点续传）
# 用法：右键「使用 PowerShell 运行」，或执行：
#   powershell -ExecutionPolicy Bypass -File E:\Projects\SharpCapture\download-model.ps1
#
# 如果还没装 aria2（多线程下载器），先执行：
#   winget install --id aria2.aria2

$ErrorActionPreference = 'Stop'

$dir = 'D:\SharpCapture\Models'
$name = 'qwen2.5-1.5b-instruct-q4_k_m.gguf'
$file = Join-Path $dir $name
$expected = 1117320736

# 魔搭社区为首选源；hf-mirror 为备用
$urls = @(
  'https://www.modelscope.cn/models/qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/master/qwen2.5-1.5b-instruct-q4_k_m.gguf',
  'https://hf-mirror.com/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf?download=true'
)

New-Item -ItemType Directory -Force $dir | Out-Null

$aria = Get-Command aria2c -ErrorAction SilentlyContinue
$ok = $false

foreach ($url in $urls) {
  Write-Host "尝试下载源: $url"

  if ($aria) {
    # 16 线程分段下载，充分利用带宽；-c 支持断点续传
    & aria2c -x 16 -s 16 -k 1M -c --retry=10 --retry-wait=3 --max-tries=0 `
      --console-log-level=warn --summary-interval=5 `
      --dir=$dir --out=$name $url
    if ($LASTEXITCODE -eq 0) { $ok = $true; break }
  }
  else {
    & curl.exe -L -C - --retry 10 --retry-all-errors --retry-delay 3 --connect-timeout 20 -o $file $url
    if ($LASTEXITCODE -eq 0) { $ok = $true; break }
  }

  Write-Host "该源失败，切换下一个..."
}

if (-not $ok) { throw "所有下载源均失败，请检查网络/代理，或先安装 aria2 后重试。" }

$actual = (Get-Item $file).Length
if ($actual -ne $expected) {
  throw "文件大小不符：期望 $expected 字节，实际 $actual 字节。请删除文件后重新运行。"
}

Write-Host "下载完成：$file"
Write-Host "接下来请在 SharpCapture 的「设置 → 翻译模型」中点击「选择本地模型…」并选中该文件。"
