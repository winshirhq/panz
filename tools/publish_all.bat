@echo off
rem ============================================================
rem  publish_all.bat - publish CLI, Helper, App, then installer.
rem
rem  ORDER MATTERS (4 steps):
rem    1. CLI    - its publish/panzcli.exe is copied by App's csproj
rem    2. Helper - its publish/Panz.Helper.exe is copied by App's csproj
rem    3. App    - embeds web/ + WebView2Loader, carries shared e_sqlite3.dll
rem    4. installer - packages the App publish dir
rem  App's publish dir is the single delivery set:
rem    Panz.exe, Panz.Helper.exe, panzcli.exe, e_sqlite3.dll, app.ico
rem  None of the three exes embeds e_sqlite3.dll; one shared dll sits next
rem  to them and SqliteNative loads it from the exe directory.
rem  Same VERARG (version) goes to CLI and App: PANZ_VERSION or 0.0.0-latest.
rem
rem  KEEP THIS FILE ASCII ONLY.
rem ============================================================
setlocal
cd /d "%~dp0.."
set "CFG=Release"
set "RID=win-x64"
set "CLI_OUT=src\Panz.Cli\bin\%CFG%\net10.0\%RID%\publish"
set "OUT=src\Panz.App\bin\%CFG%\net10.0\%RID%\publish"

rem The version shown in About and panzcli --version comes from assembly
rem metadata, while the installer takes it from the .iss define. Feed both
rem from PANZ_VERSION so they never drift. A local hand-build must not
rem produce a file whose name collides with a published release:
rem -p:Version goes through NuGet's semver check and a bare "latest" fails
rem the restore task (MSB4181), so the assembly gets 0.0.0-latest; the
rem filename label "latest" comes from .iss AppLabel.
set "VERARG=-p:Version=0.0.0-latest"
if defined PANZ_VERSION set "VERARG=-p:Version=%PANZ_VERSION%"

echo [1/4] publish Panz.Cli
call "tools\envfix.bat" publish "src\Panz.Cli\Panz.Cli.csproj" -c %CFG% -r %RID% %VERARG%
if errorlevel 1 (
    echo [!] cli publish failed
    exit /b 1
)
if not exist "%CLI_OUT%\panzcli.exe" (
    echo [!] WARNING: panzcli.exe missing from %CLI_OUT%
    echo     activation / rules upgrade in the advanced page will be unavailable.
    exit /b 2
)

echo [2/4] publish Panz.Helper
call "tools\envfix.bat" publish "src\Panz.Helper\Panz.Helper.csproj" -c %CFG% -r %RID%
if errorlevel 1 (
    echo [!] helper publish failed
    exit /b 1
)

echo [3/4] publish Panz.App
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
if not exist "%OUT%\panzcli.exe" (
    echo [!] WARNING: panzcli.exe missing from %OUT%
    echo     activation / rules upgrade in the advanced page will be unavailable.
    exit /b 2
)
if not exist "%OUT%\e_sqlite3.dll" (
    echo [!] WARNING: e_sqlite3.dll missing from %OUT%
    echo     every exe loads SQLite from its own directory; the app cannot run without it.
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

rem ---- signing (optional) -----------------------------------------
rem Set PANZ_SIGN_SHA1 to the certificate thumbprint to sign the three
rem shipped exes with Certum SimplySign. signtool must be on PATH and the
rem SimplySign Desktop session must be active. Left unset, a local build
rem stays unsigned. Each PE carries its own signature: the installer cannot
rem lend its signature to the files it installs, so the exes have to be
rem signed BEFORE ISCC packs them. e_sqlite3.dll and app.ico are not signed.
if not defined PANZ_SIGN_SHA1 goto :skip_sign_exes

where signtool >nul 2>nul
if errorlevel 1 (
    echo [!] PANZ_SIGN_SHA1 is set but signtool.exe is not on PATH
    exit /b 5
)

echo.
echo [sign] publishing exes
for %%F in (Panz.exe Panz.Helper.exe panzcli.exe) do (
    signtool sign /fd sha256 /td sha256 /tr http://time.certum.pl /sha1 %PANZ_SIGN_SHA1% "%OUT%\%%F"
    if errorlevel 1 (
        echo [!] signing failed: %%F
        exit /b 6
    )
)
for %%F in (Panz.exe Panz.Helper.exe panzcli.exe) do (
    signtool verify /pa "%OUT%\%%F"
    if errorlevel 1 (
        echo [!] signature verification failed: %%F
        exit /b 7
    )
)
:skip_sign_exes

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
echo [4/4] build installer
rem Version defaults to the .iss define; PANZ_VERSION overrides it. AppLabel is
rem what lands in the filename: a real release passes its version, a local
rem hand-build passes "latest" so the file cannot be mistaken for a release.
set "LABEL=latest"
if defined PANZ_VERSION set "LABEL=%PANZ_VERSION%"
if defined PANZ_VERSION (
    "%ISCC%" /DAppVersion=%PANZ_VERSION% /DAppLabel=%PANZ_VERSION% "installer\Panz.iss"
) else (
    "%ISCC%" /DAppVersion=0.0.0 /DAppLabel=latest "installer\Panz.iss"
)
if errorlevel 1 (
    echo [!] installer build failed
    exit /b 4
)

rem ---- sign installer (optional) ------------------------------------
if not defined PANZ_SIGN_SHA1 exit /b 0
set "SETUP=dist\Panz-%LABEL%-x64-setup.exe"
if not exist "%SETUP%" (
    echo [!] installer missing for signing: %SETUP%
    exit /b 5
)
echo.
echo [sign] installer
signtool sign /fd sha256 /td sha256 /tr http://time.certum.pl /sha1 %PANZ_SIGN_SHA1% "%SETUP%"
if errorlevel 1 (
    echo [!] signing failed: %SETUP%
    exit /b 6
)
signtool verify /pa "%SETUP%"
if errorlevel 1 (
    echo [!] signature verification failed: %SETUP%
    exit /b 7
)
exit /b 0
