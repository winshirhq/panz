@echo off
rem ============================================================
rem  scan_c_worker.bat - runs INSIDE the elevated process.
rem  Never call this directly; use scan_c_elevated.bat.
rem
rem  Runs the C# scanner only. The PS baseline step was removed on
rem  2026-11-03: the client no longer depends on the PS repo
rem  (see tools/archive/README.md if you need it back).
rem
rem  NOTE ON QUOTING: do NOT write "C:\" as an argument here.
rem  The C runtime treats the trailing backslash-quote as an
rem  escaped quote, so the program receives  C:"  and blows up.
rem  Unquoted  C:\  is fine because the path has no spaces.
rem  KEEP ASCII ONLY.
rem ============================================================
setlocal
cd /d "%~dp0.."
set "ROOT=%CD%"
set "EXE=%ROOT%\src\Panz.Cli\bin\Release\net10.0\win-x64\publish\panzcli.exe"
set "OUT_CS=%ROOT%\benchmark\scan-C-csharp.txt"
set "LOG=%ROOT%\benchmark\worker.log"

if not exist "%ROOT%\benchmark" mkdir "%ROOT%\benchmark"
if exist "%OUT_CS%" del /q "%OUT_CS%"
if exist "%LOG%" del /q "%LOG%"

echo [worker] C# scanner on C:\ ...
echo [worker] ROOT=%ROOT% >> "%LOG%"
echo [worker] EXE=%EXE% >> "%LOG%"
if exist "%EXE%" (echo [worker] exe ok >> "%LOG%") else (echo [worker] EXE MISSING >> "%LOG%")

"%EXE%" scan C:\ --min-mb 0 --top 10 --out "%OUT_CS%" >> "%LOG%" 2>&1
echo [worker] csharp exit=%ERRORLEVEL% >> "%LOG%"

exit /b 0
