#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif
#ifndef RepoRoot
  #define RepoRoot ".."
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "Anexar PDF creator"
#define AppPublisher "Anexar PDF creator"
#define AgentExeName "AnexarPdf.Agent.exe"
#define ServiceExeName "AnexarPdf.Service.exe"

[Setup]
AppId={{E8F4B9A2-6D3C-4E1F-9B7A-3C2D1E0F4A5B}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\Anexar PDF creator
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir={#OutputDir}
OutputBaseFilename=AnexarPdfCreator-Setup-{#AppVersion}-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AgentExeName}
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Files]
Source: "{#PublishDir}\{#ServiceExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\{#AgentExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\scripts\install-printer.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#RepoRoot}\scripts\uninstall-printer.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion

[Registry]
; Inicia el agente en la sesion interactiva de cualquier usuario que inicie sesion en el equipo
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AnexarPdfCreatorAgent"; ValueData: """{app}\{#AgentExeName}"""; Flags: uninsdeletevalue

[Run]
; 1. Registra servicio Windows, puerto TCP/IP 127.0.0.1:19100 e impresora virtual "Anexar PDF creator"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\install-printer.ps1"" -InstallDir ""{app}"""; StatusMsg: "Instalando impresora virtual y servicio de impresión..."; Flags: runhidden waituntilterminated

; 2. Inicia el agente directamente en la sesion interactiva (no elevada) del usuario actual
Filename: "{app}\{#AgentExeName}"; Description: "Iniciar {#AppName} en la bandeja del sistema"; Flags: nowait postinstall runasoriginaluser skipifsilent

[UninstallRun]
; Elimina impresora, puerto, servicio Windows, proceso de agente, clave de registro y datos en ProgramData
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\uninstall-printer.ps1"" -PurgeData"; RunOnceId: "UninstallAnexarPdfCreator"; Flags: runhidden waituntilterminated

[UninstallDelete]
Type: filesandordirs; Name: "{app}"
