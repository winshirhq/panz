@echo off
rem ============================================================
rem  publish_all.bat - publish Helper first, then App.
rem
rem  ORDER MATTERS: the App csproj copies Panz.Helper.exe
rem  into its own publish folder. If you publish the App alone,
rem  the package silently ships without the elevated helper and
rem  every scan falls back to normal rights (23 denied branches
rem  are then missing from the totals).
rem
rem  KEEP THIS FILE ASCII ONLY.
rem ============================================================
setlocal
cd /d "%~dp0.."
set "CFG=Release"
set "RID=win-x64"
set "OUT=src\Panz.App\bin\%CFG%\net10.0\%RID%\publish"

echo [1/2] publish Panz.Helper
call "tools\envfix.bat" publish "src\Panz.Helper\Panz.Helper.csproj" -c %CFG% -r %RID%
if errorlevel 1 (
    echo [!] helper publish failed
    exit /b 1
)

echo [2/2] publish Panz.App
call "tools\envfix.bat" publish "src\Panz.App\Panz.App.csproj" -c %CFG% -r %RID%
if errorlevel 1 (
    echo [!] app publish failed
    exit /b 1
)

if not exist "%OUT%\Panz.Helper.exe" (
    echo [!] WARNING: Panz.Helper.exe missing from %OUT%
    echo     scans will fall back to normal rights.
    exit /b 2
)

rem Symbols: Panz.pdb alone is 45 MB and carries full method names and line
rem numbers. Keep them out of the package folder, but stay next to it so a
rem local crash dump can still be resolved.
set "SYM=%OUT%\..\symbols"
if exist "%OUT%\*.pdb" (
    if not exist "%SYM%" md "%SYM%"
    move /y "%OUT%\*.pdb" "%SYM%" >nul
)

echo.
echo published:
dir /b "%OUT%"
echo.
for %%I in ("%SYM%") do echo symbols: %%~fI
exit /b 0
