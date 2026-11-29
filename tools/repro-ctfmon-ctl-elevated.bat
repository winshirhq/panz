@echo off
rem ============================================================================
rem  Panz - agent-side launcher: run the ctfmon strict comparison as admin.
rem
rem  Why a .bat wrapper: elevating a .bat directly is unreliable (ShellExecute
rem  may return 1223 without showing UAC at all). Elevating powershell.exe -
rem  a real executable - shows the prompt reliably. So this file does not
rem  elevate itself; it asks Windows to start powershell.exe with the runas
rem  verb and waits for the run to finish.
rem
rem  -WindowStyle Hidden is deliberate. The console has QuickEdit enabled, and
rem  one click inside the window puts it into text-selection mode, which blocks
rem  every write from any process attached to it. This harness prints ~40
rem  progress lines plus a summary; a stray click would stall it mid-run.
rem
rem  powershell.exe is referenced by ABSOLUTE path: the bare name only
rem  resolves when PATH contains WindowsPowerShell\v1.0, and agent sandboxes
rem  trim PATH down.
rem
rem  Keep ASCII + CRLF.
rem ============================================================================
setlocal EnableExtensions
set "LOG=%~dp0elevated-ctl.log"
set "PS1=%~dp0repro-ctfmon-ctl.ps1"
set "PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not defined ROUNDS set "ROUNDS=3"
if not defined ONLY set "ONLY=panz,sdk-ctl,sdk-child"

>>"%LOG%" echo [%DATE% %TIME%] launch rounds=%ROUNDS% only=%ONLY%

"%PSEXE%" -NoProfile -Command "Start-Process -FilePath '%PSEXE%' -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','%PS1%','-Rounds','%ROUNDS%','-Only','%ONLY%' -Verb RunAs -WindowStyle Hidden -Wait"
set "RC=%errorlevel%"

>>"%LOG%" echo [%DATE% %TIME%] elevate-return=%RC%
echo elevate-return=%RC%
exit /b %RC%
