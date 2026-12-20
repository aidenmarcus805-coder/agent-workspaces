@echo off
setlocal
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "tools=%%i"
if not defined tools exit /b 1
call "%tools%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
pushd "%~dp0..\build"
cl /nologo /O2 /MT /std:c++17 /LD /EHsc ..\apps\desktop\Direct.cpp ..\apps\desktop\Composition.cpp /link /OUT:WorkspaceDirect.dll d2d1.lib dwrite.lib windowsapp.lib CoreMessaging.lib
if errorlevel 1 exit /b 1
cl /nologo /std:c++17 /O2 /MT /EHsc ..\packages\mcp\Relay.cpp /link /OUT:WorkspaceRelay.next.exe bcrypt.lib crypt32.lib
set "result=%errorlevel%"
popd
exit /b %result%
