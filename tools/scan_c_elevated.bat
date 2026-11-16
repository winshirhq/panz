@echo off
rem ============================================================
rem  scan_c_elevated.bat - A/B run entry point (no admin needed).
rem
rem  Launches scan_c_worker.bat elevated via UAC. One prompt, one scan:
rem    benchmark\scan-C-csharp.txt   C# scanner
rem
rem  The PowerShell baseline step is gone (2026-11-03) - the client no longer
rem  depends on the PS repo. tools\archive\README.md explains how to bring it
rem  back. The A/B figures in docs\impl\S4-full-disk-ab.md are from the era
rem  when BOTH ran in the same session: a historical number is not a baseline,
rem  the disk changes between runs.
rem
rem  WRITES: only the file above. No database, nothing under panz\data\.
rem  KEEP ASCII ONLY. No spaces in %ROOT%, so no nested quoting needed.
rem ============================================================
setlocal
cd /d "%~dp0.."
set "ROOT=%CD%"
set "WORKER=%ROOT%\tools\scan_c_worker.bat"

if not exist "%WORKER%" (
    echo [!] worker not found: %WORKER%
    exit /b 1
)

echo [1/2] launching elevated worker - UAC prompt follows
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath 'cmd.exe' -ArgumentList '/c','%WORKER%' -Verb RunAs -Wait"

echo.
echo [2/2] done. results:
echo ---------------------------------------------------------------
type "%ROOT%\benchmark\scan-C-csharp.txt" 2>nul
echo ---------------------------------------------------------------
exit /b 0
