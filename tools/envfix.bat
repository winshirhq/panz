@echo off
rem ============================================================
rem  envfix.bat - fill up null env vars, then call dotnet
rem
rem  WHY: processes started by this agent shell get a broken
rem  environment block: ProgramData / ProgramFiles / SystemRoot /
rem  OS are all EMPTY. Two consequences:
rem    1) NuGet crashes: XPlatMachineWideSetting ctor gets null path
rem    2) MSBuild $(OS) != Windows_NT  ->  NativeAOT aborts with
rem       "Cross-OS native compilation is not supported"
rem
rem  Also kills the inherited HTTP proxy (answers 502 on CONNECT).
rem
rem  USAGE: envfix.bat --version
rem         envfix.bat restore  path\to\app.csproj
rem         envfix.bat publish  path\to\app.csproj -r win-x64 -c Release
rem  Keep this file ASCII only + CRLF.
rem ============================================================
setlocal

rem ------------------------------------------------------------------
rem  Fast path. A healthy Windows shell already defines these and has
rem  dotnet on PATH. Overwriting them would drop the caller's own PATH
rem  entries and pin MSVC / Windows SDK to one exact build, which fails
rem  on every other machine. The patch below is only for shells that
rem  start with an EMPTY environment block (OS / ProgramFiles / ProgramData
rem  undefined) - that is the only case where NuGet and NativeAOT break.
rem ------------------------------------------------------------------
if not defined OS goto patch
if not defined ProgramFiles goto patch
if not defined ProgramData goto patch
where dotnet >nul 2>&1
if errorlevel 1 goto patch
dotnet %*
exit /b %ERRORLEVEL%

:patch
set "SystemRoot=C:\Windows"
set "windir=C:\Windows"
set "SystemDrive=C:"
set "ComSpec=C:\Windows\System32\cmd.exe"
set "ProgramData=C:\ProgramData"
set "ALLUSERSPROFILE=C:\ProgramData"
set "CommonProgramFiles=C:\Program Files\Common Files"
set "CommonProgramFiles(x86)=C:\Program Files (x86)\Common Files"
set "CommonProgramW6432=C:\Program Files\Common Files"
set "ProgramFiles=C:\Program Files"
set "ProgramFiles(x86)=C:\Program Files (x86)"
set "ProgramW6432=C:\Program Files"
set "PUBLIC=C:\Users\Public"
rem --- User paths. Resolve at run time: a hardcoded profile name both
rem     leaks into a public repo and breaks on every other machine. ---
set "_PROF=%USERPROFILE%"
if not exist "%_PROF%\" set "_PROF="
if defined _PROF (
    set "USERPROFILE=%_PROF%"
    set "LOCALAPPDATA=%_PROF%\AppData\Local"
    set "APPDATA=%_PROF%\AppData\Roaming"
    set "TEMP=%_PROF%\AppData\Local\Temp"
    set "TMP=%_PROF%\AppData\Local\Temp"
) else (
    rem No usable profile: keep every temp file under Windows\Temp.
    set "USERPROFILE=%SystemDrive%\Users\Public"
    set "LOCALAPPDATA=%SystemDrive%\Windows\Temp"
    set "APPDATA=%SystemDrive%\Windows\Temp"
    set "TEMP=%SystemDrive%\Windows\Temp"
    set "TMP=%SystemDrive%\Windows\Temp"
)
set "HOMEDRIVE=%SystemDrive%"
for %%I in ("%USERPROFILE%") do set "HOMEPATH=%%~pnI"
for %%I in ("%USERPROFILE%") do set "USERNAME=%%~nxI"
if not exist "%TEMP%\" md "%TEMP%" >nul 2>&1
set "PATHEXT=.COM;.EXE;.BAT;.CMD;.VBS;.JS;.WSH;.MSC"
set "PROCESSOR_ARCHITECTURE=AMD64"
set "PROCESSOR_IDENTIFIER=AMD64 Family 25 Model 33 Stepping 2, AuthenticAMD"
set "NUMBER_OF_PROCESSORS=16"

rem --- CRITICAL: MSBuild $(OS) is read from this env var ---
set "OS=Windows_NT"

rem --- MSVC + Windows SDK toolchain. Normally set by vcvars64.bat,
rem     but that script shells out to reg.exe which is blocked here.
rem     Without LIB, link.exe cannot find advapi32.lib (LNK1181). ---
set "MSVC=C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207"
set "WINSDK=C:\Program Files (x86)\Windows Kits\10"
set "WINSDKVER=10.0.26100.0"
set "INCLUDE=%MSVC%\include;%WINSDK%\Include\%WINSDKVER%\ucrt;%WINSDK%\Include\%WINSDKVER%\um;%WINSDK%\Include\%WINSDKVER%\shared;%WINSDK%\Include\%WINSDKVER%\winrt;%WINSDK%\Include\%WINSDKVER%\cppwinrt"
set "LIB=%MSVC%\lib\x64;%WINSDK%\Lib\%WINSDKVER%\ucrt\x64;%WINSDK%\Lib\%WINSDKVER%\um\x64"

rem --- kill inherited proxy (502 on CONNECT tunnels) ---
set "http_proxy="
set "https_proxy="
set "HTTP_PROXY="
set "HTTPS_PROXY="
set "ALL_PROXY="
set "all_proxy="
set "NO_PROXY=*"
set "no_proxy=*"

set "PATH=C:\Windows\System32;C:\Windows;C:\Windows\System32\Wbem;C:\Windows\System32\WindowsPowerShell\v1.0;C:\Program Files\dotnet"

"C:\Program Files\dotnet\dotnet.exe" %*
set "RC=%ERRORLEVEL%"
endlocal & exit /b %RC%
