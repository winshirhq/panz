@echo off
rem ============================================================
rem  publish_all.bat - publish Helper, then App, then the installer.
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

echo [1/3] publish Panz.Helper
call "tools\envfix.bat" publish "src\Panz.Helper\Panz.Helper.csproj" -c %CFG% -r %RID%
if errorlevel 1 (
    echo [!] helper publish failed
    exit /b 1
)

echo [2/3] publish Panz.App
rem The version shown in About comes from the assembly metadata, while the
rem installer takes it from the .iss define. Feed both from PANZ_VERSION or
rem they drift: the exe would report 0.1.0 while the package says 0.2.0, and
rem the update check would keep offering a version the user already has.
set "VERARG="
rem A local hand-build must not produce a file whose name collides with a
rem published release. -p:Version goes through NuGet's semver check and a bare
rem "latest" fails the restore task (MSB4181), so the assembly gets
rem 0.0.0-latest; the filename label "latest" comes from the .iss AppLabel.
set "VERARG=-p:Version=0.0.0-latest"
if defined PANZ_VERSION set "VERARG=-p:Version=%PANZ_VERSION%"
call "tools\envfix.bat" publish "src\Panz.App\Panz.App.csproj" -c %CFG% -r %RID% %VERARG%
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

rem ---- installer -------------------------------------------------
rem Inno Setup lands in one of three places depending on how it was installed.
rem winget puts it under LOCALAPPDATA (per-user, no UAC); the official
rem installer uses Program Files. Check all of them before giving up.
set "ISCC="
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
rem Package managers (choco, scoop) put ISCC on PATH instead of the three
rem fixed locations above. CI installs it that way, so check PATH last.
if not defined ISCC for /f "delims=" %%I in ('where iscc 2^>nul') do if not defined ISCC set "ISCC=%%I"

if not defined ISCC (
    echo.
    echo [!] Inno Setup 6 not found - installer skipped.
    echo     winget install JRSoftware.InnoSetup
    exit /b 3
)

echo.
echo [3/3] build installer
rem Version defaults to the .iss define; PANZ_VERSION overrides it. AppLabel is
rem what lands in the filename: a real release passes its version, a local
rem hand-build passes "latest" so the file cannot be mistaken for a release.
if defined PANZ_VERSION (
    "%ISCC%" /DAppVersion=%PANZ_VERSION% /DAppLabel=%PANZ_VERSION% "installer\Panz.iss"
) else (
    "%ISCC%" /DAppVersion=0.0.0 /DAppLabel=latest "installer\Panz.iss"
)
if errorlevel 1 (
    echo [!] installer build failed
    exit /b 4
)
exit /b 0
