<div align="center">
  <img src="SharpCapture/Assets/icon_src/app_icon_master.png" width="110" alt="锐截 SharpCapture" />

  # 锐截 SharpCapture

  **轻量、离线可用的 Windows 截屏 · 滚动长截图 · OCR 文字识别 · 多引擎翻译工具**

  Windows 10 / 11 (x64) · C# · WPF · .NET 8 · MIT 开源

  [下载安装包](https://github.com/zhusong0912/SharpCapture/releases) · [加入 QQ 交流群](https://qm.qq.com/q/fdt9aXpTSE)
</div>

---

## 项目简介

锐截（SharpCapture）是一款面向 Windows 的桌面效率工具，把日常最常用的几种屏幕操作整合在一个常驻托盘的小程序里：

- 框选截图、标注、贴图钉屏、**滚动长截图**
- 截屏 OCR 文字识别（本地 PP-OCRv5 模型，离线可用）
- **截屏翻译 / 划词翻译 / 输入翻译**：本地 Qwen2.5-1.5B 离线翻译 + 微软、B 站、MyMemory、谷歌、OpenAI 兼容接口，多引擎并行、卡片展示
- 译文与原文 **朗读**（Windows 内置语音）
- 全局热键、开机自启、系统托盘、TTime 风格设置页

> 定位：一款中文优先、开箱即用的截屏翻译工具。全程无需注册账号，离线也能完成截屏、OCR 与本地翻译。

## 功能特性

| 模块 | 说明 |
| --- | --- |
| 截图与标注 | 全局热键框选截图，支持矩形/箭头/画笔/文字/马赛克等标注，可复制、保存、贴图 |
| 贴图钉屏 | 截图后钉在桌面，支持滚轮缩放、透明度、拖动、关闭 |
| 滚动长截图 | 框选区域后**手动滚动**（鼠标滚轮 / 方向键），程序自动拼接；左键结束，避免滚过头 |
| OCR 文字识别 | 基于 RapidOcrNet 与 PP-OCRv5 模型，本地离线识别；`Alt+S` 静默识别直接复制 |
| 本地翻译 | 内置 Qwen2.5-1.5B-Instruct（GGUF，Q4_K_M），CPU 推理，完全离线，首次使用时自动下载模型 |
| 在线翻译 | 微软翻译、B 站 Index-Translate、MyMemory（以上免密钥，默认开启）；谷歌翻译（免密钥，国内普遍不可达，默认关闭）；任意 OpenAI 兼容接口（可填智谱等，需在设置里配置地址与密钥） |
| 多引擎卡片 | 启用的引擎并行翻译，每个引擎独立卡片显示状态、耗时、译文，可单独朗读 / 复制；单个引擎失败互不影响，在线失败可回退本地引擎 |
| 语言选择 | 源语言（自动识别或指定）与目标语言共 10 种，支持一键互换，并可在设置页设默认值 |
| 朗读 | 原文与译文均可朗读，按语言自动匹配 Windows 语音，可调语速 |
| 内存优化 | 本地模型闲置 5 分钟自动卸载权重（内存从约 1.2GB 回落到约 200MB），翻译上下文 1024，翻译质量不变 |
| 系统集成 | 全局热键（可自定义）、开机自启、托盘最小化、设置页即时生效 |

## 系统要求

- **系统**：Windows 10 / 11 x64
- **运行时**：无需预装。程序采用自包含发布，已把 .NET 8 桌面运行时打进安装包；机器上装了 .NET 6/7/8/10 都不影响，也不会被使用。
- **可选**：Inno Setup 6.5+（仅打安装包时需要）

## 快速开始

### 直接使用

前往 [Releases 页面](https://github.com/zhusong0912/SharpCapture/releases) 下载 `SharpCapture-setup-x.y.z.exe` 安装即可。首次安装后 OCR 模型随安装包附带，本地翻译模型会在首次翻译时引导下载。

### 从源码构建

```bash
git clone https://github.com/zhusong0912/SharpCapture.git
cd SharpCapture
dotnet publish SharpCapture/SharpCapture.csproj -c Release -r win-x64
```

发布产物位于 `SharpCapture/bin/Publish/`，运行其中的 `SharpCapture.exe` 即可。`csproj` 已固定 `RuntimeIdentifier=win-x64`、`SelfContained=true`，所以产物自带 .NET 8 运行时，无需在目标机安装 .NET；打包内容未压缩约 228MB（不含首次翻译时才下载的约 1.04GB 本地模型）。

> 说明：如果确实想改回框架依赖以减小体积，可把 `csproj` 中的 `SelfContained` 改为 `false`，此时目标机需要 .NET 8 Desktop Runtime（x64）；项目已设置 `RollForward=Major`，这种模式下只有 .NET 10 的机器也能运行。

### 打安装包

先用 `dotnet publish SharpCapture/SharpCapture.csproj -c Release -r win-x64` 生成 `SharpCapture/bin/Publish/`，再用 Inno Setup 6 打开 `SharpCapture/SharpCapture.iss`，按 `F9` 编译，安装包输出到仓库上一级目录，文件名形如 `SharpCapture-setup.0.1.4.exe`。由于内含 .NET 运行时与 OCR 模型，安装包实测约 **83MB**（打包内容未压缩约 228MB，Inno Setup 固实压缩后 83MB；本地翻译模型不随包分发，首次翻译时另行下载）；远程更新下载量也按这个大小估算。

### 版本号与自动更新

- **版本号唯一来源**：`SharpCapture/version.ini` 中的 `[version] number=0.1.4`。`SharpCapture.csproj` 编译时自动读取它写入程序集版本、文件版本与产品版本；安装脚本也读取同一文件生成安装包名与卸载信息；界面（主窗、设置页、托盘菜单）显示当前版本。
- **发版流程**：修改 `SharpCapture/version.ini`（如 `0.2.0`）→ 用 Release 重新 `dotnet publish` → 编译安装包 → 在 GitHub 创建标签 `v0.2.0` 的 Release，并上传 `SharpCapture-setup.0.2.0.exe` 作为附件（名称包含 `setup` 的 `.exe` 会被优先识别为更新安装包）。
- **客户端更新**：程序启动约 6 秒后后台请求 `https://api.github.com/repos/zhusong0912/SharpCapture/releases/latest` 比较版本号，有新版本时通过托盘气泡提示；也可在托盘右键「检查更新」或「设置 → 关于与更新」手动检查。点击「下载并安装」会下载安装包并静默安装、自动重启。「设置 → 关于与更新」可选择下载源：自动（默认，直连速度持续低于 120KB/s 时 8 秒后切换镜像）、GitHub 直连、ghproxy 镜像、ghfast 镜像；进度条会显示当前下载源、百分比和实时速度。

## 使用说明

### 默认热键

| 功能 | 默认热键 | 备注 |
| --- | --- | --- |
| 截图 | `Alt+X` | 框选后进入标注 / 贴图 / 长截图页面 |
| 截屏翻译 | `Alt+W` | 框选区域 → OCR → 翻译，直接出译文 |
| 划词翻译 | `Alt+E` | 翻译当前选中的文字 |
| 输入翻译 | `Alt+Q` | 弹出输入框，输入文字后翻译 |
| 静默 OCR | `Alt+S` | 框选识别文字并直接复制结果 |

在 **设置 → 热键** 中还可以为「延时 3 秒截图、截图后直接复制、截图后直接保存、截图后直接贴图、框选后直接滚动长截图、文字识别后复制」等动作绑定自己的热键。托盘菜单的热键标签会随改绑同步刷新。

### 翻译与朗读

- 翻译窗口顶部为原文区（可修改，改完点「翻译」或按 `Enter` 重译）；原文卡片右下角有「朗读」按钮。
- 原文下方是语言选择栏：`源语言 ⇄ 目标语言`，可选择「自动识别」或指定具体语言。
- 每张引擎卡片显示引擎名称、状态、耗时，以及「朗读」「复制」按钮；底部可「复制全部」。
- **设置 → 翻译模型**：每个引擎都有独立开关，未启用的引擎不参与翻译；右侧区域配置当前选中引擎的参数。
- **设置 → 常规**：可设置默认源语言 / 目标语言、朗读语速、开机自启、贴图透明度、翻译窗口默认置顶等。

### 模型说明

| 模型 | 用途 | 获取方式 |
| --- | --- | --- |
| PP-OCRv5（`models/v5`） | 文字检测、方向分类、识别 | 随安装包分发（约 30MB）；缺失时程序会引导从 hf-mirror / ModelScope 下载 |
| Qwen2.5-1.5B-Instruct GGUF | 本地离线翻译 | 不随仓库与安装包分发（约 1.04GB）；首次翻译时自动下载到程序目录 `models/`，也可在设置中导入本地模型文件 |

本地翻译模型在翻译时加载，**闲置 5 分钟后自动卸载释放内存**，下次翻译自动重新加载（约多 2–3 秒），不影响翻译质量。

## 项目结构

```
截屏软件/
├── SharpCapture/                  # 主程序（WPF，net8.0-windows）
│   ├── App.xaml / App.xaml.cs      # 启动、托盘、热键分发、各窗口调度
│   ├── version.ini                 # 版本号唯一来源（当前 0.1.4，发版只改这里）
│   ├── Models/                     # AppConfig、语言目录、热键/翻译配置
│   ├── Services/                   # 截图、滚动拼接、OCR、朗读、热键、配置、自启、远程更新等
│   │   ├── AppInfo.cs              # 应用名称、版本号与仓库地址
│   │   ├── UpdateService.cs        # GitHub Releases 检查更新、下载安装包、启动安装
│   │   ├── Translation/            # 翻译工作流与 6 个引擎（本地 Qwen / 微软 / B站 / MyMemory / 谷歌 / OpenAI 兼容）
│   │   └── ...
│   ├── Views/                      # 截图遮罩、翻译窗、设置窗、下载窗、贴图窗等
│   ├── Assets/                     # 应用图标与图标源文件
│   ├── Installer/Languages/        # Inno Setup 简体中文语言包
│   └── SharpCapture.iss            # 安装包脚本（版本号读取 version.ini）
├── LICENSE
└── README.md
```

## 已知限制

- 仅支持 Windows 10/11 x64。
- 在线翻译依赖外网（微软 / B 站 / MyMemory / 谷歌 / 自定义接口），网络环境受限时对应卡片会显示失败原因，可在设置中关闭在线引擎、改用本地引擎或自定义 OpenAI 兼容接口。
- 滚动长截图要求滚动过程中内容连续可见，滚动过快或存在遮挡、吸顶元素时可能匹配失败。
- 划词翻译通过读取剪贴板获取选中文字，首次使用会短暂占用剪贴板。
- 本地翻译模型约 1.04GB，使用 CPU 推理，翻译速度取决于机器性能；首次加载约 2–3 秒，闲置 5 分钟后自动释放内存。

## 社区与支持

- **QQ 交流群**：[点击加入](https://qm.qq.com/q/fdt9aXpTSE) —— 提需求、报 bug、第一时间拿到内测版
- **GitHub Issues**：[提交问题与建议](https://github.com/zhusong0912/SharpCapture/issues)
- **Releases**：[下载安装包与查看更新日志](https://github.com/zhusong0912/SharpCapture/releases)

如果这个项目对你有帮助，欢迎点个 Star 或分享给身边的人。

## 第三方组件与致谢

- [RapidOcrNet](https://github.com/RapidAI/RapidOcrNet) — OCR 推理（PP-OCRv5 模型）
- [LLamaSharp](https://github.com/SciSharp/LLamaSharp) — 本地 GGUF 模型推理
- [Qwen2.5-1.5B-Instruct](https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct) — 本地离线翻译模型（Apache-2.0）
- [Inno Setup](https://jrsoftware.org/isinfo.php) 及其简体中文语言包

## 开源许可

本项目基于 [MIT License](LICENSE) 开源。欢迎 Issue 与 Pull Request。
