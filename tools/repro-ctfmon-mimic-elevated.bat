@echo off
rem  Elevate repro-ctfmon-mimic.ps1 (control vs raw API bisect, ctfmon killed every round).
rem  Same pattern as repro-ctfmon-ctl-elevated.bat - elevate powershell.exe, not the bat:
rem  ShellExecute on a .bat may return 1223 without ever showing UAC.
rem  Keep ASCII + CRLF.
setlocal EnableExtensions
set "LOG=%~dp0elevated-mimic.log"
set "PS1=%~dp0repro-ctfmon-mimic.ps1"
set "PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not defined ROUNDS set "ROUNDS=3"

>>"%LOG%" echo [%DATE% %TIME%] launch rounds=%ROUNDS%

"%PSEXE%" -NoProfile -Command "Start-Process -FilePath '%PSEXE%' -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','%PS1%','-Rounds','%ROUNDS%' -Verb RunAs -WindowStyle Hidden -Wait"
set "RC=%errorlevel%"
>>"%LOG%" echo [%DATE% %TIME%] elevate-return=%RC%
echo elevate-return=%RC%
exit /b %RC%
