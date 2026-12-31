; 锐截 SharpCapture —— Inno Setup 6 安装脚本
;
; 编译方法：安装 Inno Setup 6 后，用 Inno Setup Compiler 打开本文件，按 F9 编译。
;           输出到项目上一级目录（SharpCapture-setup.<版本号>.exe）
;           版本号统一从同目录 version.ini 读取，与程序集版本、界面显示、远程更新共用一份，
;           发版只需修改 version.ini 后重新 publish 与编译安装包。
; 中文语言：Installer\Languages\ChineseSimplified.isl（Inno Setup 6.5+，已随项目附带）
;
; 设计说明（相对旧版脚本的修正）：
;   1. 不再注册 .exe 文件关联。旧脚本的 ChangesAssociations=yes + .exe ProgID 会劫持
;      系统所有 exe 的打开方式，属于严重错误，已删除。
;   2. 不再把 1.1GB 的翻译模型 qwen2.5-1.5b-instruct-q4_k_m.gguf 打进安装包。
;      程序首次翻译时会自动弹出下载窗（App.xaml.cs 的 EnsureModelReadyAsync），
;      从镜像下载到安装目录\Models\；设置里也可手动下载/导入本地模型。
;   3. 保留 models\v5（约 30MB）与 models\v6\ppocrv6_dict.txt（约 75KB）：OCR 文字检测/方向分类/
;      中英文最小识别模型随程序分发，保证装完即可识别中文；高精度 PP-OCRv6 medium（约 76MB）与
;      PP-OCRv5 server（约 84MB）不打包、也不自动下载，由用户在设置页按需下载并切换。
;   4. 卸载时清理 HKCU Run 开机自启项（由程序「设置 → 常规」写入），避免残留。
;   5. 根目录 *.dll / *.json / *.pdb 用通配符包含。旧脚本逐条列举，漏掉了精简输出后
;      扁平到 exe 根目录的 onnxruntime.dll、libSkiaSharp.dll 等，装完 OCR 直接失效。
;      通配符可避免以后新增依赖再次漏打包。
;
; 提示：程序为自包含发布（SelfContained=true），.NET 8 桌面运行时已打进安装包，
;       目标机无需预装任何 .NET 运行时；代价是安装包约 90MB（已含最小 OCR 模型）。

#define MyAppName "锐截 SharpCapture"
; 版本号唯一来源：version.ini 的 [version] number。缺少该文件时回退到 0.1.0。
#define MyAppVersion Trim(ReadIni(AddBackslash(SourcePath) + "version.ini", "version", "number", "0.1.1"))
#define MyAppPublisher "旧时光的信"
#define MyAppExeName "SharpCapture.exe"
#define MyAppRunKey "SharpCapture"
; 发布产物目录：先执行 dotnet publish -c Release -r win-x64
; csproj 已配置 SelfContained=true 且 PublishDir=bin\Publish，脚本只认这个目录。
#define MySourceDir "bin\Publish"
#define DoubleAmp(Value) StringChange(Value, "&", "&&")

[Setup]
; AppId 是唯一标识，升级安装必须保持不变，请勿修改。
AppId={{6E0E0BE9-C0F3-45BA-895E-5E6CE72634DD}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductVersion={#MyAppVersion}.0
VersionInfoDescription={#MyAppName} 安装程序
; 程序启动时持有 SharpCapture_SingleInstance 互斥量，安装/覆盖前由安装器识别并请求关闭
AppMutex=SharpCapture_SingleInstance
; 覆盖安装时先关闭正在运行的旧版本，安装结束后静默更新由 [Run] 自动重新启动
CloseApplications=yes
RestartApplications=no
; 安装到当前用户的 Program Files，无需管理员权限；开机自启写 HKCU，与当前用户一致。
; DisableDirPage=no：即使检测到旧版本安装目录，也始终显示「选择目标位置」页，方便用户换磁盘。
DisableDirPage=no
AlwaysShowDirOnReadyPage=yes
DefaultDirName={userpf}\SharpCapture
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
; 程序使用 win-x64 原生库，只允许装在 64 位 Windows。
ArchitecturesAllowed=x64compatible
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..
OutputBaseFilename=SharpCapture-setup.{#MyAppVersion}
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
; 主程序与所有扁平依赖（自包含运行时含 createdump.exe 等；OCR 原生库 onnxruntime.dll / libSkiaSharp.dll 也在根目录）
Source: "{#MySourceDir}\*.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MySourceDir}\*.pdb"; DestDir: "{app}"; Flags: ignoreversion
; OCR 最小模型（约 30MB，必需）+ v6 字典（约 75KB）；高精度 v6 medium / v5 server 识别模型与翻译 GGUF 模型不打包，由用户在设置页按需下载。
; Excludes 兜底：即使 bin\Publish\models 里残留了自动下载的高精度模型或临时文件，也绝不打进安装包。
Source: "{#MySourceDir}\models\v5\*"; DestDir: "{app}\models\v5"; Excludes: "ch_PP-OCRv5_rec_server.onnx,*.download.*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#MySourceDir}\models\v6\*"; DestDir: "{app}\models\v6"; Excludes: "PP-OCRv6_rec_medium.onnx,*.download.*"; Flags: ignoreversion recursesubdirs createallsubdirs
; 原生库仅 win-x64（约 20MB），供翻译引擎按 CPU 指令集加载。
Source: "{#MySourceDir}\runtimes\*"; DestDir: "{app}\runtimes"; Flags: ignoreversion recursesubdirs createallsubdirs
; 注意: 请勿对任何共享系统文件使用 "Flags: ignoreversion"。

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#DoubleAmp(MyAppName)}}"; Flags: nowait postinstall skipifsilent
; 程序内「下载并安装更新」使用 /SILENT 参数安装，安装完成后自动重新启动程序
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: IsSilentInstall

[UninstallDelete]
; 卸载时清理用户在设置页手动下载的高精度 OCR 模型与未完成的临时下载文件
Type: files; Name: "{app}\models\v5\ch_PP-OCRv5_rec_server.onnx"
Type: files; Name: "{app}\models\v5\*.download.*"
Type: files; Name: "{app}\models\v6\PP-OCRv6_rec_medium.onnx"
Type: files; Name: "{app}\models\v6\*.download.*"

[Code]
// 安装时不写开机自启（交由程序设置项控制），卸载时清理残留启动项。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppRunKey}');
end;

function IsSilentInstall: Boolean;
begin
  Result := WizardSilent;
end;
