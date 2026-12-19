; 锐截 SharpCapture —— Inno Setup 6 安装脚本
;
; 编译方法：安装 Inno Setup 6 后，用 Inno Setup Compiler 打开本文件，按 F9 编译。
;           输出到项目上一级目录（SharpCapture-setup.0.1.0.exe）
; 中文语言：Installer\Languages\ChineseSimplified.isl（Inno Setup 6.5+，已随项目附带）
;
; 设计说明（相对旧版脚本的修正）：
;   1. 不再注册 .exe 文件关联。旧脚本的 ChangesAssociations=yes + .exe ProgID 会劫持
;      系统所有 exe 的打开方式，属于严重错误，已删除。
;   2. 不再把 1.1GB 的翻译模型 qwen2.5-1.5b-instruct-q4_k_m.gguf 打进安装包。
;      程序首次翻译时会自动弹出下载窗（App.xaml.cs 的 EnsureModelReadyAsync），
;      从镜像下载到安装目录\Models\；设置里也可手动下载/导入本地模型。
;   3. 保留 models\v5（约 30MB）：OCR 的文字检测/方向分类/英文识别模型由 RapidOcrNet
;      依赖，没有在线下载通道，必须随程序分发。
;   4. 卸载时清理 HKCU Run 开机自启项（由程序「设置 → 常规」写入），避免残留。
;   5. 根目录 *.dll / *.json / *.pdb 用通配符包含。旧脚本逐条列举，漏掉了精简输出后
;      扁平到 exe 根目录的 onnxruntime.dll、libSkiaSharp.dll 等，装完 OCR 直接失效。
;      通配符可避免以后新增依赖再次漏打包。
;
; 提示：程序是框架依赖（SelfContained=false），目标机需要 .NET 8 桌面运行时。
;       若目标机没有，请先安装 .NET 8 Desktop Runtime (x64)。

#define MyAppName "锐截 SharpCapture"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "旧时光的信"
#define MyAppExeName "SharpCapture.exe"
#define MyAppRunKey "SharpCapture"
#define MySourceDir "bin\Debug\net8.0-windows"
#define DoubleAmp(Value) StringChange(Value, "&", "&&")

[Setup]
; AppId 是唯一标识，升级安装必须保持不变，请勿修改。
AppId={{6E0E0BE9-C0F3-45BA-895E-5E6CE72634DD}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
; 安装到当前用户的 Program Files，无需管理员权限；开机自启写 HKCU，与当前用户一致。
DefaultDirName={userpf}\SharpCapture
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
; 程序使用 win-x64 原生库，只允许装在 64 位 Windows。
ArchitecturesAllowed=x64compatible
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..
OutputBaseFilename=SharpCapture-setup.0.1.0
SetupIconFile=Assets\app.ico
SolidCompression=yes
WizardStyle=modern dynamic

[Languages]
; 中文排第一，作为默认安装语言。
Name: "chinesesimplified"; MessagesFile: "Installer\Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 主程序与所有扁平依赖（含 onnxruntime.dll / libSkiaSharp.dll / onnxruntime_providers_shared.dll）
Source: "{#MySourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.pdb"; DestDir: "{app}"; Flags: ignoreversion
; OCR 模型（约 30MB，必需）；翻译 GGUF 模型不打包，安装后由程序引导下载。
Source: "{#MySourceDir}\models\v5\*"; DestDir: "{app}\models\v5"; Flags: ignoreversion recursesubdirs createallsubdirs
; 原生库仅 win-x64（约 20MB），供翻译引擎按 CPU 指令集加载。
Source: "{#MySourceDir}\runtimes\*"; DestDir: "{app}\runtimes"; Flags: ignoreversion recursesubdirs createallsubdirs
; 注意: 请勿对任何共享系统文件使用 "Flags: ignoreversion"。

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#DoubleAmp(MyAppName)}}"; Flags: nowait postinstall skipifsilent

[Code]
// 安装时不写开机自启（交由程序设置项控制），卸载时清理残留启动项。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppRunKey}');
end;
