; Game Fixer installer (Inno Setup 6.3+). Built by .github/workflows/build.yml:
;   ISCC.exe /DAppVersion=0.1.0 /DAppDir=..\out\app /DWrapperDir=..\out\wrapper installer\GameFixer.iss
; [untested] Not yet run on the Dev Kit.

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef AppDir
  #define AppDir "..\out\app"
#endif
#ifndef WrapperDir
  #define WrapperDir "..\out\wrapper"
#endif

[Setup]
AppId={{6B8E3C2A-5F1D-4C7B-9A43-2E7D1F0B9C55}
AppName=Game Fixer
AppVersion={#AppVersion}
AppPublisher=Project Volterra GPU Fixes
DefaultDirName={autopf}\Game Fixer
DisableProgramGroupPage=yes
DisableDirPage=yes
WizardStyle=modern
; Native ARM64 app; refuses to install anywhere else.
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
; Admin once, for the GPU timeout registry keys and Program Files.
PrivilegesRequired=admin
OutputDir=..\out\installer
OutputBaseFilename=GameFixer-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
UninstallDisplayName=Game Fixer
UninstallDisplayIcon={app}\GameFixer.exe
; The GPU timeout settings only take effect after a restart.
AlwaysRestart=yes

[Files]
Source: "{#AppDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
Source: "{#WrapperDir}\dxgi.dll"; DestDir: "{app}\payload\wrapper"; Flags: ignoreversion
Source: "{#WrapperDir}\d3d11.dll"; DestDir: "{app}\payload\wrapper"; Flags: ignoreversion
Source: "{#WrapperDir}\d3d12.dll"; DestDir: "{app}\payload\wrapper"; Flags: ignoreversion
Source: "..\profiles\*.json"; DestDir: "{app}\profiles"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Game Fixer"; Filename: "{app}\GameFixer.exe"
Name: "{autodesktop}\Game Fixer"; Filename: "{app}\GameFixer.exe"

[Registry]
; Open Game Fixer once after the restart, so the user doesn't have to find it.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\RunOnce"; ValueType: string; \
  ValueName: "GameFixerFirstRun"; ValueData: """{app}\GameFixer.exe"""; Flags: uninsdeletevalue

; The GPU timeout keys (TdrDelay/TdrDdiDelay) are left at Windows' defaults.
; Raising them makes a GPU hang freeze the PC for longer without preventing it
; (failing-games research, Dec 2026); the wrapper's frame pacing rules avoid
; the long GPU batches that cause hangs instead. Uninstall still restores the
; keys if an earlier version of Game Fixer changed them.

[UninstallRun]
; Remove per-game changes, then put the registry keys back.
; [limitation] Runs as the admin account that uninstalls. If that is a different
; Windows account from the player's, use "Undo everything" in the app first.
Filename: "{app}\GameFixer.exe"; Parameters: "--undo-all"; Flags: runhidden waituntilterminated; RunOnceId: "UndoAll"
Filename: "{app}\GameFixer.exe"; Parameters: "--undo-system"; Flags: runhidden waituntilterminated; RunOnceId: "UndoSystem"
