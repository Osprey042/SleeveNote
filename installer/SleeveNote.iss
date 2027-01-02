#ifndef MyAppVersion
  #define MyAppVersion "1.5.3"
#endif

[Setup]
AppId={{B7E4F3D2-8A1C-4E9B-9C5D-3F2A7E18C604}}
AppName=Sleeve Note
AppVersion={#MyAppVersion}
AppPublisher=Osprey042
AppPublisherURL=https://github.com/Osprey042/SleeveNote
AppSupportURL=https://github.com/Osprey042/SleeveNote/issues
AppUpdatesURL=https://github.com/Osprey042/SleeveNote/releases
DefaultDirName={autopf}\Sleeve Note
DefaultGroupName=Sleeve Note
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\SleeveNote.exe
UninstallDisplayName=Sleeve Note
AppMutex=AppleMusicCompanion_SingleInstance_Mutex
CloseApplications=force
OutputDir=..\release
OutputBaseFilename=SleeveNote_v{#MyAppVersion}_Setup_win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
#if FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 / Create desktop shortcut"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "开机自动在后台托盘启动 Sleeve Note / Launch on Windows startup"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\*"; DestDir: "{app}"; Excludes: "uninstall.ps1,uninstall.cmd"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Sleeve Note"; Filename: "{app}\SleeveNote.exe"
Name: "{group}\{cm:UninstallProgram,Sleeve Note}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Sleeve Note"; Filename: "{app}\SleeveNote.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SleeveNote"; ValueData: """{app}\SleeveNote.exe"" --startup"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\SleeveNote.exe"; Description: "运行 Sleeve Note / Launch Sleeve Note"; Flags: nowait postinstall skipifsilent

[Code]
const
  MB_DEFBUTTON2_FLAG = $00000100;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  Answer: Integer;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SleeveNote');
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MusicCompanion');
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AppleMusicCompanion');

    DataDir := ExpandConstant('{localappdata}\AppleMusicCompanion');
    if DirExists(DataDir) and (not UninstallSilent()) then
    begin
      Answer := MsgBox(
        '是否同时删除个人听歌统计、评分、短评与缓存数据？' + #13#10 +
        '(Delete personal listening stats, ratings, notes, and cached overrides?)' + #13#10 + #13#10 +
        '数据目录 / Folder: ' + DataDir + #13#10 + #13#10 +
        '选择“否 / No”（推荐）可保留个人数据，方便以后重装或升级恢复。',
        mbConfirmation,
        MB_YESNO or MB_DEFBUTTON2_FLAG);
      if Answer = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;