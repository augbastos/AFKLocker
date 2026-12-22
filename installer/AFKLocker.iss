; AFKLocker installer (Inno Setup 6)
;
; Installs per-user by default so no elevation prompt is needed just to get a
; shortcut on the desktop. The power settings AFKLocker changes belong to the
; user's own power plan, which does not require administrator rights on a
; normal Windows install.
;
; Build:  ISCC.exe /O<output dir> installer\AFKLocker.iss
; Expects the compiled binaries in build\ (run tools\Build.ps1 first).

#define AppName        "AFKLocker"
#define AppVersion     "0.8.0"
#define AppPublisher   "Augusto Bastos"
#define AppUrl         "https://github.com/augbastos/AFKLocker"
#define AppExe         "AFKLocker.exe"
#define SetupExe       "AFKLockerSetup.exe"
#define WatcherExe     "AFKLockerWatcher.exe"

[Setup]
AppId={{7C4E1F2A-9B3D-4E6F-8A15-2D7C4B9E0A33}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
LicenseFile=..\LICENSE
OutputBaseFilename=AFKLocker-{#AppVersion}-setup
SetupIconFile=..\assets\afklocker.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=6.3
AppCopyright=Copyright (C) 2026 {#AppPublisher}
; Makes Setup notify the shell after installing and uninstalling, so the
; right-click entry below appears and disappears without restarting Explorer.
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "displayoff"; Description: "Also create a ""Display Off"" shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "..\build\AFKLocker.exe";       DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\AFKLockerSetup.exe";  DestDir: "{app}"; Flags: ignoreversion
; Always installed, but only ever runs if the user turns on automatic locking.
Source: "..\build\AFKLockerWatcher.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\AFKLocker.Core.dll";  DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md";                 DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE";                   DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}";       Filename: "{app}\{#AppExe}";   Comment: "Lock this PC and keep it running"
Name: "{group}\{#AppName} Setup"; Filename: "{app}\{#SetupExe}"; Comment: "Check and configure Windows power settings"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}";   Comment: "Lock this PC and keep it running"; Tasks: desktopicon
Name: "{autodesktop}\{#AppName} Display Off"; Filename: "{app}\{#AppExe}"; Parameters: "--display-off"; Comment: "Turn the display off without locking"; Tasks: displayoff

[Registry]
; Adds "AFKLocker Setup" to the right-click menu of the AFKLocker shortcut, so
; the settings window is one click away instead of a trip to the Start menu.
;
; AppliesTo is what keeps this out of every other shortcut's menu: without it,
; a verb on lnkfile would appear on every shortcut the user owns. Filtering by
; file name is not elegant, but it is what actually works here - filtering by
; the shortcut's resolved target (System.Link.TargetParsingPath) was tried and
; silently matches nothing. The wildcard means renaming the shortcut, or having
; a second copy, still shows the entry.
;
; HKA so a per-user install writes HKCU and an all-users install writes HKLM.
Root: HKA; Subkey: "Software\Classes\lnkfile\shell\AFKLockerSetup"; ValueType: string; ValueName: ""; ValueData: "AFKLocker Setup"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\lnkfile\shell\AFKLockerSetup"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#SetupExe},0"
Root: HKA; Subkey: "Software\Classes\lnkfile\shell\AFKLockerSetup"; ValueType: string; ValueName: "AppliesTo"; ValueData: "System.FileName:""AFKLocker*"""
Root: HKA; Subkey: "Software\Classes\lnkfile\shell\AFKLockerSetup\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#SetupExe}"""

[Run]
; An upgrade closes the background helper to replace its file, so start it again, on silent installs
; too. It reads the saved settings and exits at once when none of them needs it.
Filename: "{app}\{#WatcherExe}"; Flags: nowait runasoriginaluser; Check: HelperMayStart
; Opening setup after install is the honest default: AFKLocker is not useful
; until Windows is actually configured for closed-lid operation. Installing
; never turns automatic locking on - that is a choice made in Setup.
Filename: "{app}\{#SetupExe}"; Description: "Check this machine's power settings now"; Flags: postinstall nowait skipifsilent

[Code]
// The helper must never run elevated, and runasoriginaluser cannot drop the rights of an installer
// that was itself started as administrator. fltmc succeeds only with those rights. With UAC off
// every process has them, the helper started at sign-in too, so that is no escalation.
function HelperMayStart: Boolean;
var
  ResultCode: Integer;
  Uac: Cardinal;
begin
  Result := True;
  if not IsAdmin then
    Exit;
  if RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System', 'EnableLUA', Uac)
     and (Uac = 0) then
    Exit;
  Result := ExecAsOriginalUser(ExpandConstant('{sys}\fltmc.exe'), '', '', SW_HIDE,
                               ewWaitUntilTerminated, ResultCode) and (ResultCode <> 0);
end;

// Uninstalling asks whether to put the power settings back. Some people
// deliberately keep the machine configured this way and only want the
// shortcuts gone, so this is a question rather than an automatic revert.
// A silent uninstall restores, which is the least surprising default for
// unattended removal.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SetupPath: String;
  AppPath: String;
  LightingHelper: String;
  ResultCode: Integer;
  ShouldRestore: Boolean;
  FindRec: TFindRec;
  Started: Boolean;
  Cleaned: Boolean;
  Restored: Boolean;
begin
  if CurUninstallStep <> usUninstall then
    Exit;

  SetupPath := ExpandConstant('{app}\{#SetupExe}');
  if not FileExists(SetupPath) then
    Exit;

  // Always remove the helper and its autostart entry. Leaving something behind
  // that starts at sign-in after the program is gone would be wrong, so this is
  // not a question - unlike the power settings below.
  //
  // Both the boolean return and ResultCode are checked. Discarding them meant an
  // uninstall could report success while a sign-in entry survived, pointing into
  // a folder about to be deleted, with no AFKLocker left to remove it.
  Started := Exec(SetupPath, '--disable-autolock-silent', '', SW_HIDE,
                  ewWaitUntilTerminated, ResultCode);
  Cleaned := Started and (ResultCode = 0);

  if not Cleaned then
  begin
    Log('AFKLocker: helper cleanup did not complete (ResultCode ' + IntToStr(ResultCode) + ')');
    if not UninstallSilent then
    begin
      // 2: the startup entry is gone and only the running helper would not stop.
      if Started and (ResultCode = 2) then
        MsgBox('AFKLocker''s background helper is still running.' + #13#10 + #13#10 +
               'Its startup entry was removed, so it will not start again after you sign out.' + #13#10 + #13#10 +
               'The uninstall will continue.',
               mbInformation, MB_OK)
      else
        MsgBox('AFKLocker could not finish removing its background helper.' + #13#10 + #13#10 +
               'A startup entry named "AFKLocker Watcher" may still exist. You can remove it ' +
               'in Task Manager, under Startup apps.' + #13#10 + #13#10 +
               'The uninstall will continue.',
               mbInformation, MB_OK);
    end;
  end;

  AppPath := ExpandConstant('{app}\{#AppExe}');
  if FileExists(AppPath) then
  begin
    // An AFK session cut short by a crash or restart leaves its temporary lid
    // values for sign-in recovery. Do that recovery now, then remove the sign-in
    // entry, which would otherwise point at a deleted program. A silent
    // uninstall needs it too, with no dialog to wait on.
    if UninstallSilent then
      Exec(AppPath, '--recover --quiet', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
    else
      Exec(AppPath, '--recover', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // Kept when the values are still saved: a session that is still open owns them,
    // and its program file stays on disk while it runs. Ending it puts the lid back;
    // if the PC restarts first, this entry does.
    if not FileExists(ExpandConstant('{localappdata}\AFKLocker\power-session.txt')) then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', 'AFKLocker recovery');

    // Keyboard lighting lives outside {app}: a helper in Program Files and two
    // scheduled tasks, all created with administrator approval. Removing them
    // needs that approval again, so ask for it rather than leave elevated tasks
    // behind that point at nothing. ShellExec reports no exit code, so success
    // is judged by whether the helper is gone.
    LightingHelper := ExpandConstant('{commonpf}\AFKLocker Keyboard Lighting\{#AppExe}');
    if FileExists(LightingHelper) then
    begin
      if not UninstallSilent then
        ShellExec('runas', AppPath, '--disable-keyboard-lighting', '', SW_HIDE,
                  ewWaitUntilTerminated, ResultCode);

      if FileExists(LightingHelper) then
      begin
        Log('AFKLocker: keyboard lighting helper was not removed');
        if not UninstallSilent then
          MsgBox('AFKLocker could not remove its keyboard lighting helper.' + #13#10 + #13#10 +
                 'Two scheduled tasks named "AFKLocker Keyboard Lighting" and the folder ' +
                 ExpandConstant('{commonpf}\AFKLocker Keyboard Lighting') + ' may still exist. ' +
                 'You can delete them as an administrator.' + #13#10 + #13#10 +
                 'The uninstall will continue.',
                 mbInformation, MB_OK);
      end;
    end;
  end;

  if UninstallSilent then
    ShouldRestore := True
  else
  begin
    // No saved backup means there is nothing to put back, so there is nothing to ask.
    ShouldRestore := FindFirst(ExpandConstant('{localappdata}\AFKLocker\power-backup-*.txt'), FindRec);
    if ShouldRestore then
    begin
      FindClose(FindRec);
      ShouldRestore :=
        MsgBox('Restore the Windows power settings AFKLocker changed?' + #13#10 + #13#10 +
               'Yes - put the lid close and sleep settings back the way they were.' + #13#10 +
               'No  - leave this machine configured for closed-lid operation.',
               mbConfirmation, MB_YESNO) = IDYES;
    end;
  end;

  if ShouldRestore then
  begin
    // A failure here must never block the uninstall: the backup files stay on
    // disk either way, so the values can still be restored by hand. It must not
    // be silent either - the machine would keep running with the lid shut while
    // the person believed they had put it back.
    Restored := Exec(SetupPath, '--restore-silent', '', SW_HIDE,
                     ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);

    if not Restored then
    begin
      Log('AFKLocker: power settings restore did not complete (ResultCode ' + IntToStr(ResultCode) + ')');
      if not UninstallSilent then
        MsgBox('AFKLocker could not put all of the power settings back.' + #13#10 + #13#10 +
               'This machine may still be set to keep running with the lid closed. Your ' +
               'original values are still saved in:' + #13#10 +
               ExpandConstant('{localappdata}\AFKLocker') + #13#10 + #13#10 +
               'You can change them yourself in Control Panel, Power Options, Change plan ' +
               'settings, Change advanced power settings.' + #13#10 + #13#10 +
               'The uninstall will continue.',
               mbInformation, MB_OK);
    end;
  end;
end;
