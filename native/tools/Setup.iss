; Only bin is exchanged by the in-app updater. Keep unins*.exe and its log in the parent.
[Setup]
AppId=CrossPost.Native
AppName=CrossPost Native
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\CrossPostNative
DisableDirPage=no
UsePreviousAppDir=yes
DisableWelcomePage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\CrossPost.Native.Prototype,Local\CrossPost.Native.Worker,Local\CrossPost.Native.Updater
CloseApplications=no
RestartApplications=no
SetupIconFile=..\..\app\web\crosspost.ico
UninstallDisplayIcon={app}\bin\CrossPost.Native.exe
OutputDir=..\artifacts
OutputBaseFilename=CrossPost-Native-{#AppVersion}-win-x64-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\artifacts\win-x64\*"; DestDir: "{app}\bin"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\CrossPost Native"; Filename: "{app}\bin\CrossPost.Native.exe"; WorkingDir: "{app}\bin"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
  Key: String;
begin
  if CurUninstallStep = usUninstall then begin
    Key := 'Software\Microsoft\Windows\CurrentVersion\Run';
    if RegQueryStringValue(HKCU, Key, 'CrossPost.Native', Command) and
       (CompareText(Command, ExpandConstant('"{app}\bin\CrossPost.Native.exe"')) = 0) then
      RegDeleteValue(HKCU, Key, 'CrossPost.Native');
  end;
end;
