; Installs for the person who runs it, without administrator rights. Recordings, settings and the account
; are in other folders and stay when the app is updated or removed.
[Setup]
AppId={{7B0C2C55-4F0E-4E0B-9C55-6E8A1B8C2F41}
AppName=IPTV DVR
AppVersion={#AppVersion}
VersionInfoVersion={#NumericVersion}
AppPublisher=IPTV DVR contributors
DefaultDirName={localappdata}\Programs\IPTV DVR
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SourceDir=..\..\dist\work\win-x64\iptv-dvr
OutputDir=..\..\..
OutputBaseFilename=iptv-dvr-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no
UninstallDisplayName=IPTV DVR

[Tasks]
Name: startup; Description: "Start the DVR when I sign in to Windows (needed to record on time)"

[InstallDelete]
; Web pages of the version before.
Type: filesandordirs; Name: "{app}\wwwroot"

[Files]
Source: "*"; DestDir: "{app}"; Excludes: "Install-Service.ps1,Remove-Service.ps1"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userprograms}\IPTV DVR"; Filename: "{app}\Dvr.Host.exe"; Parameters: "--open"; Comment: "Open the DVR in your browser"
Name: "{userstartup}\IPTV DVR"; Filename: "{app}\Dvr.Host.exe"; Tasks: startup

[Run]
Filename: "{app}\Dvr.Host.exe"; Parameters: "--open"; Description: "Open the DVR"; Flags: nowait postinstall skipifsilent

[Code]
// The DVR has no window to close. Only the one in this folder is stopped. It picks up its recordings when it starts again.
procedure StopDvr;
var Code: Integer;
begin
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -Command "Get-Process Dvr.Host,ffmpeg,ffprobe -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith(''' +
    ExpandConstant('{app}') + '\'', [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force; Start-Sleep 1"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if DirExists(ExpandConstant('{app}')) then StopDvr;
  Result := '';
end;

// An update from inside the app can bring files this installer never saw. Only what the app itself lists is removed.
procedure RemoveUpdatedFiles;
var Lines: TArrayOfString; I: Integer; Name, Folder: String;
begin
  if not LoadStringsFromFile(ExpandConstant('{app}\files.txt'), Lines) then exit;
  for I := 0 to GetArrayLength(Lines) - 1 do begin
    Name := Lines[I];
    StringChangeEx(Name, '/', '\', True);
    if (Name = '') or (Pos('..', Name) > 0) or (Pos(':', Name) > 0) or (Pos('\', Name) = 1) then continue;
    DeleteFile(ExpandConstant('{app}\') + Name);
    Folder := ExtractFileDir(Name);
    // Removes empty folders only.
    while Folder <> '' do begin
      RemoveDir(ExpandConstant('{app}\') + Folder);
      Folder := ExtractFileDir(Folder);
    end;
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if Step = usUninstall then begin
    StopDvr;
    RemoveUpdatedFiles;
  end;
end;
