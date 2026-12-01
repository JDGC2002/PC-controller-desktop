#ifndef AppVersion
  #error Specify AppVersion with /DAppVersion.
#endif
#ifndef PayloadDir
  #error Specify PayloadDir with /DPayloadDir.
#endif
#ifndef InstallerOutput
  #error Specify InstallerOutput with /DInstallerOutput.
#endif

[Setup]
AppId=PCController.Desktop
AppName=PC Controller
AppVersion={#AppVersion}
AppPublisher=PC Controller
AppPublisherURL=https://pc-controller.jhondgomez.com/
DefaultDirName={localappdata}\Programs\PC Controller
DefaultGroupName=PC Controller
DisableProgramGroupPage=yes
DisableDirPage=auto
DisableStartupPrompt=yes
PrivilegesRequired=lowest
MinVersion=10.0.22000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\PCController.exe
CloseApplications=yes
RestartApplications=no
OutputDir={#InstallerOutput}
OutputBaseFilename=PCController-Setup
SetupIconFile=..\assets\pc-controller.ico
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PayloadDir}\PCController.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "PCController.installed"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\PC Controller"; Filename: "{app}\PCController.exe"

[Run]
Filename: "{app}\PCController.exe"; Description: "Abrir PC Controller"; Flags: nowait postinstall skipifsilent

[Code]
function OpenProcess(Access: DWORD; Inherit: Boolean; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

var
  RestartInstalledApp: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ParentPid: Integer;
  Handle: THandle;
begin
  Result := '';
  ParentPid := StrToIntDef(ExpandConstant('{param:APP_PID|}'), 0);
  if ParentPid > 0 then begin
    Handle := OpenProcess($00100000, False, ParentPid);
    if Handle <> 0 then begin
      try
        if WaitForSingleObject(Handle, 30000) <> 0 then begin
          Result := 'PC Controller sigue abierto. Cierra la aplicación desde la bandeja de Windows.';
          Exit;
        end;
      finally
        CloseHandle(Handle);
      end;
    end;
    RestartInstalledApp := True;
  end;
  if CheckForMutexes('Local\PCController.Desktop.45873') then
    Result := 'Cierra PC Controller desde su icono en la bandeja y vuelve a intentar.';
end;

procedure DeinitializeSetup();
var
  Code: Integer;
  Exe: String;
begin
  if not RestartInstalledApp then Exit;
  Exe := ExpandConstant('{app}\PCController.exe');
  if FileExists(Exe) then
    Exec(Exe, ExpandConstant('{param:APP_ARGS|}'), ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Value, Exe: String;
begin
  if Step <> usUninstall then Exit;
  Exe := '"' + ExpandConstant('{app}\PCController.exe') + '"';
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'PCController', Value) and
     (CompareText(Copy(Value, 1, Length(Exe)), Exe) = 0) then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'PCController');
end;
