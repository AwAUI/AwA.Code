; Inno Setup 6 User-Setup script for AwA Code (Windows x64 / ARM64)
; Invoked by scripts/package-release.mjs with:
;   ISCC /DAppVersion=0.1.0 /DAppNumericVersion=0.1.0.0 /DArchAllowed=x64compatible
;        /DSourceDir=... /DOutputDir=... /DOutputBaseFilename=... /DIconFile=...

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion "0.0.0.0"
#endif
#ifndef ArchAllowed
  #define ArchAllowed "x64compatible"
#endif
#ifndef SourceDir
  #error "SourceDir must be defined via /DSourceDir=..."
#endif
#ifndef OutputDir
  #define OutputDir "artifacts\release"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "AwA.Code-Setup"
#endif

[Setup]
AppId={{5B9E7C4A-8D2F-4E1B-9A63-3F8C2D1E4A7B}
AppName=AwA Code
AppVersion={#AppVersion}
AppVerName=AwA Code {#AppVersion}
AppPublisher=AwAUI
AppPublisherURL=https://github.com/AwAUI/AwA.Code
AppSupportURL=https://github.com/AwAUI/AwA.Code/issues
AppUpdatesURL=https://github.com/AwAUI/AwA.Code/releases
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductName=AwA Code
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoDescription=AwA Code Setup
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\AwA Code
DefaultGroupName=AwA Code
AllowNoIcons=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
#ifdef IconFile
SetupIconFile={#IconFile}
#endif
UninstallDisplayIcon={app}\AwA Code.exe
UninstallDisplayName=AwA Code (User)
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
ChangesEnvironment=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "addtopath"; Description: "Add 'awacode' command to PATH (requires shell restart)"; GroupDescription: "Other:"
Name: "addcontextmenufiles"; Description: "Add ""Open with AwA Code"" action to Windows Explorer file context menu"; GroupDescription: "Other:"; Flags: unchecked
Name: "addcontextmenufolders"; Description: "Add ""Open with AwA Code"" action to Windows Explorer directory context menu"; GroupDescription: "Other:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\AwA Code"; Filename: "{app}\AwA Code.exe"; AppUserModelID: "com.awa.code"
Name: "{autodesktop}\AwA Code"; Filename: "{app}\AwA Code.exe"; AppUserModelID: "com.awa.code"; Tasks: desktopicon

[Registry]
; File context menu (HKCU - no elevation required)
Root: HKCU; Subkey: "Software\Classes\*\shell\AwACode"; ValueType: string; ValueName: ""; ValueData: "Open with AwA Code"; Tasks: addcontextmenufiles; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\AwACode"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\AwA Code.exe"; Tasks: addcontextmenufiles
Root: HKCU; Subkey: "Software\Classes\*\shell\AwACode\command"; ValueType: string; ValueName: ""; ValueData: """{app}\AwA Code.exe"" ""%1"""; Tasks: addcontextmenufiles

; Directory context menu (HKCU - no elevation required)
Root: HKCU; Subkey: "Software\Classes\Directory\shell\AwACode"; ValueType: string; ValueName: ""; ValueData: "Open with AwA Code"; Tasks: addcontextmenufolders; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\AwACode"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\AwA Code.exe"; Tasks: addcontextmenufolders
Root: HKCU; Subkey: "Software\Classes\Directory\shell\AwACode\command"; ValueType: string; ValueName: ""; ValueData: """{app}\AwA Code.exe"" ""%V"""; Tasks: addcontextmenufolders

Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\AwACode"; ValueType: string; ValueName: ""; ValueData: "Open with AwA Code"; Tasks: addcontextmenufolders; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\AwACode"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\AwA Code.exe"; Tasks: addcontextmenufolders
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\AwACode\command"; ValueType: string; ValueName: ""; ValueData: """{app}\AwA Code.exe"" ""%V"""; Tasks: addcontextmenufolders

[Run]
Filename: "{app}\AwA Code.exe"; Description: "{cm:LaunchProgram,AwA Code}"; Flags: nowait postinstall skipifsilent shellexec

[Code]
const
  EnvironmentKey = 'Environment';

function PathContainsEntry(const PathValue, Entry: string): Boolean;
var
  NormalizedPath: string;
  NormalizedEntry: string;
begin
  NormalizedPath := ';' + Uppercase(PathValue) + ';';
  NormalizedEntry := ';' + Uppercase(RemoveBackslashUnlessRoot(Entry)) + ';';
  Result := (Pos(NormalizedEntry, NormalizedPath) > 0) or
            (Pos(';' + Uppercase(AddBackslash(Entry)) + ';', NormalizedPath) > 0);
end;

procedure AddDirToUserPath(const DirToAdd: string);
var
  CurrentPath: string;
  CleanDir: string;
begin
  CleanDir := RemoveBackslashUnlessRoot(DirToAdd);
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath) then
    CurrentPath := '';

  if PathContainsEntry(CurrentPath, CleanDir) then
    Exit;

  if (CurrentPath <> '') and (CurrentPath[Length(CurrentPath)] <> ';') then
    CurrentPath := CurrentPath + ';';

  CurrentPath := CurrentPath + CleanDir;
  RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath);
end;

procedure RemoveDirFromUserPath(const DirToRemove: string);
var
  CurrentPath: string;
  Remaining: string;
  Part: string;
  NewPath: string;
  SepPos: Integer;
  TargetUpper: string;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath) then
    Exit;

  TargetUpper := Uppercase(RemoveBackslashUnlessRoot(DirToRemove));
  Remaining := CurrentPath;
  NewPath := '';

  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Part := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Part := Remaining;
      Remaining := '';
    end;

    Part := Trim(Part);
    if (Part <> '') and (Uppercase(RemoveBackslashUnlessRoot(Part)) <> TargetUpper) then
    begin
      if NewPath <> '' then
        NewPath := NewPath + ';';
      NewPath := NewPath + Part;
    end;
  end;

  if NewPath <> CurrentPath then
    RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', NewPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddDirToUserPath(ExpandConstant('{app}\bin'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromUserPath(ExpandConstant('{app}\bin'));
end;
