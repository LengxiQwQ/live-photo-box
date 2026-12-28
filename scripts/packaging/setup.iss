; ============================================
; Live Photo Box Inno Setup 安装包脚本
; 配合 build-release.ps1 使用
; 包含 GUI + CLI（livephotobox-boot.exe 及别名）
; ============================================

#define AppName "Live Photo Box"
#define AppPublisher "LengxiQwQ"
#define AppURL "https://github.com/LengxiQwQ/live-photo-box"
#define AppExeName "Live Photo Box.exe"
#ifndef SOURCE_DIR
  #define SourceDir "..\..\publish\portable_x64"
#else
  #define SourceDir SOURCE_DIR
#endif
#ifndef OUTPUT_DIR
  #define OutputDir "..\..\publish"
#else
  #define OutputDir OUTPUT_DIR
#endif
#define IconFile "..\..\LivePhotoBox\Assets\Icons\AppIcon.ico"

; VERSION 是 Windows 文件版本，VERSION_SHORT 是公开发布版本。
#ifndef VERSION
  #define VERSION "1.0.0.0"
#endif
#ifndef VERSION_SHORT
  #define VERSION_SHORT "1.0.0"
#endif

[Setup]
AppId={{B3E8F5A2-9D4C-4F1A-A6E7-8B2C0D5F3A9E}}
AppName={#AppName}
AppVerName={#AppName} {#VERSION_SHORT}
AppVersion={#VERSION_SHORT}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
AllowNoIcons=yes
LicenseFile=..\..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=Live-Photo-Box-v{#VERSION_SHORT}-x64-setup
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2
SolidCompression=no
LZMAUseSeparateProcess=yes
WizardStyle=modern
AppCopyright=Copyright (C) 2026 LengxiQwQ
VersionInfoCompany={#AppPublisher}
VersionInfoCopyright=Copyright (C) 2026 LengxiQwQ. Licensed under GPL v3.0
VersionInfoDescription=Unifying all live photo protocols on Windows
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#VERSION}
VersionInfoProductTextVersion={#VERSION_SHORT}
VersionInfoVersion={#VERSION}
; ── 系统要求 ────────────────────────────────────────────────
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; ── 安装行为 ────────────────────────────────────────────────
PrivilegesRequired=admin
CloseApplications=yes
RestartApplications=no
ShowLanguageDialog=no
; 安装 / 卸载时刷新环境变量（PATH 变更生效）
ChangesEnvironment=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
; CLI 添加到 PATH（默认勾选；不用 checkedonce → 升级时沿用上次勾选状态，而不是强制不勾）
Name: "addpath"; Description: "Add Live Photo Box to system PATH (allows livephotobox / lpb from any terminal)"; GroupDescription: "CLI tools:"

[InstallDelete]
; Retire only the previous Beta desktop launcher and its own runtime files.
Type: files; Name: "{app}\LivePhotoBox.Avalonia.exe"
Type: files; Name: "{app}\LivePhotoBox.Avalonia.dll"
Type: files; Name: "{app}\LivePhotoBox.Avalonia.deps.json"
Type: files; Name: "{app}\LivePhotoBox.Avalonia.runtimeconfig.json"
Type: files; Name: "{app}\LivePhotoBox.Avalonia.pdb"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

; ── PATH 环境变量（仅安装时，用户勾选 addpath Task） ─────────
[Registry]
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; \
    ValueType: expandsz; ValueName: "Path"; ValueData: "{olddata};{app}"; \
    Tasks: addpath; Check: NeedsAddPath(ExpandConstant('{app}'))

; ── 卸载时清理运行时产生的数据 ──────────────────────────
; 注意：{app} 中的安装文件由 Inno Setup 自动根据安装日志删除；
; [UninstallDelete] 负责清理安装后运行时生成的文件。
[UninstallDelete]
; 整个 %LOCALAPPDATA%\LivePhotoBox（含 Logs、WebView2、Dumps 等）
Type: filesandordirs; Name: "{localappdata}\LivePhotoBox"
; 临时文件：预览解包缓存与更新暂存目录
Type: filesandordirs; Name: "{%TEMP}\LivePhotoBox"
Type: filesandordirs; Name: "{%TEMP}\LivePhotoBox_Demo"
Type: filesandordirs; Name: "{%TEMP}\LivePhotoBox_Update"
Type: filesandordirs; Name: "{%TEMP}\LivePhotoBox_CliUpdate"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall runasoriginaluser; Check: ShouldLaunchAfterInstall

; ── PATH 添加 / 移除 ──────────────────────────────────────
[Code]
function TrimTrailingSlash(const Value: string): string;
begin
  Result := Value;
  while (Length(Result) > 3) and (Result[Length(Result)] = '\') do
    Result := Copy(Result, 1, Length(Result) - 1);
end;

function ShouldLaunchAfterInstall: boolean;
begin
  if not WizardSilent then
  begin
    Result := True;
    exit;
  end;
  Result := ExpandConstant('{param:LPB_LAUNCH|0}') = '1';
end;

function NeedsAddPath(Param: string): boolean;
var
  OrigPath, TargetNorm, EntryNorm: string;
  StartIdx, SemiIdx: Integer;
begin
  if not RegQueryStringValue(HKEY_LOCAL_MACHINE,
    'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
    'Path', OrigPath) then
  begin
    Result := True;
    exit;
  end;

  TargetNorm := UpperCase(TrimTrailingSlash(ExpandConstant(Param)));
  Result := True;
  StartIdx := 1;
  while StartIdx <= Length(OrigPath) do
  begin
    SemiIdx := Pos(';', Copy(OrigPath, StartIdx, MaxInt));
    if SemiIdx = 0 then
    begin
      EntryNorm := UpperCase(TrimTrailingSlash(Trim(Copy(OrigPath, StartIdx, MaxInt))));
      StartIdx := Length(OrigPath) + 1;
    end
    else
    begin
      EntryNorm := UpperCase(TrimTrailingSlash(Trim(Copy(OrigPath, StartIdx, SemiIdx - 1))));
      StartIdx := StartIdx + SemiIdx;
    end;
    if (EntryNorm <> '') and (EntryNorm = TargetNorm) then
    begin
      Result := False;
      exit;
    end;
  end;
end;

// 卸载时从 PATH 移除安装目录（严格保持 REG_EXPAND_SZ），仅在安装目录为空时移除空目录
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  OrigPath, NewPath, Part, AppNorm: string;
  AppPath: string;
  StartIdx, SemiIdx: Integer;
  ResultCode: Integer;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    AppPath := ExpandConstant('{app}');
    AppNorm := UpperCase(TrimTrailingSlash(AppPath));

    // 1. 从系统 PATH 中移除安装目录，并保持 REG_EXPAND_SZ 防止 %SystemRoot% 失效
    if RegQueryStringValue(HKEY_LOCAL_MACHINE,
      'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
      'Path', OrigPath) then
    begin
      NewPath := '';
      StartIdx := 1;
      while StartIdx <= Length(OrigPath) do
      begin
        SemiIdx := Pos(';', Copy(OrigPath, StartIdx, MaxInt));
        if SemiIdx = 0 then
        begin
          Part := Copy(OrigPath, StartIdx, MaxInt);
          StartIdx := Length(OrigPath) + 1;
        end
        else
        begin
          Part := Copy(OrigPath, StartIdx, SemiIdx - 1);
          StartIdx := StartIdx + SemiIdx;
        end;

        if (Trim(Part) <> '') and (UpperCase(TrimTrailingSlash(Trim(Part))) <> AppNorm) then
        begin
          if NewPath <> '' then
            NewPath := NewPath + ';';
          NewPath := NewPath + Part;
        end;
      end;

      if NewPath <> OrigPath then
        RegWriteExpandStringValue(HKEY_LOCAL_MACHINE,
          'SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
          'Path', NewPath);
    end;

    // 2. 卸载器退出后仅移除空安装目录（绝不使用 /S /Q，防止误删自定义目录中的无关文件）
    Exec(ExpandConstant('{cmd}'), '/C (ping -n 3 127.0.0.1 >nul) && rmdir "' + AppPath + '" 2>nul',
         '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;
