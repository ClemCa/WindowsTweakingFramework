@echo off
setlocal
if /i "%VSCMD_ARG_TGT_ARCH%"=="x64" if defined VCToolsInstallDir goto build

set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if exist "%vswhere%" (
    for /f "usebackq delims=" %%i in (`"%vswhere%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find VC\Auxiliary\Build\vcvars64.bat`) do set "vcvars=%%i"
)
if not defined vcvars (
    echo Explorer tray hook skipped: install MSVC x64 build tools and a Windows SDK to include it.
    exit /b 0
)
call "%vcvars%" >nul
if errorlevel 1 exit /b %errorlevel%

:build
cl.exe /nologo /LD /MT /O2 /W4 /WX /guard:cf "%~dp0ExplorerTrayHook.c" user32.lib /link /OUT:ExplorerTrayHook.dll /guard:cf
exit /b %errorlevel%
