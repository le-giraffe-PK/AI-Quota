@echo off
rem AI Quota - build (C# + WebView2). Output: dist\AI-Quota\  and  dist\AI-Quota.zip
rem Testing next to a running copy: set OUT=%TEMP%\aq-build and NOPAUSE=1 first (no zip, dist is left alone).
chcp 65001 >nul
setlocal
cd /d "%~dp0"

rem Find a modern C# compiler (Roslyn). It ships with "Build Tools for Visual Studio" (free) or any Visual Studio.
set "CSC="
for %%P in (
  "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
  "%ProgramFiles%\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe"
  "%ProgramFiles%\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe"
  "%ProgramFiles%\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe"
  "%ProgramFiles(x86)%\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
) do if exist %%P if not defined CSC set "CSC=%%~P"
if not defined CSC goto nocsc

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "DOZIP="
if not defined OUT (set "OUT=dist\AI-Quota" & set "DOZIP=1")
set "STAGE=%TEMP%\aq-stage"

rem 1) shared\ is the source of the UI; the app serves the copies in app\www\.
copy /y shared\quota-ui.js app\www\ >nul
copy /y shared\quota-ui.css app\www\ >nul

rem A running copy locks the files in dist. Stop here instead of leaving the folder half deleted.
if defined DOZIP (
  tasklist /fi "imagename eq AIQuota.exe" 2>nul | "%SystemRoot%\System32\find.exe" /i "AIQuota.exe" >nul
  if not errorlevel 1 goto running
)

rem 2) Compile into a temp folder first: a failed build never touches the working copy in dist.
if exist "%STAGE%" rmdir /s /q "%STAGE%"
mkdir "%STAGE%"
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /out:"%STAGE%\AIQuota.exe" ^
  /win32icon:app\assets\icon.ico /win32manifest:app\app.manifest /resource:app\assets\icon.ico,AIQuota.icon.ico ^
  /r:"%FW%\mscorlib.dll" /r:"%FW%\System.dll" /r:"%FW%\System.Core.dll" /r:"%FW%\System.Drawing.dll" ^
  /r:"%FW%\System.Windows.Forms.dll" /r:"%FW%\System.Net.Http.dll" ^
  /r:app\lib\Newtonsoft.Json.dll /r:app\lib\Microsoft.Web.WebView2.Core.dll /r:app\lib\Microsoft.Web.WebView2.WinForms.dll ^
  app\src\*.cs
if errorlevel 1 goto failed

rem 3) Libraries and UI next to the exe, then swap the finished folder in
copy /y app\lib\*.dll "%STAGE%\" >nul
xcopy /e /i /y /q app\www "%STAGE%\www" >nul
if exist "%OUT%" rmdir /s /q "%OUT%"
if exist "%OUT%" goto running
mkdir "%OUT%"
xcopy /e /i /y /q "%STAGE%" "%OUT%" >nul
rmdir /s /q "%STAGE%"

rem 4) Zip it (Windows 10/11 has tar)
if defined DOZIP (
  if exist dist\AI-Quota.zip del dist\AI-Quota.zip
  tar -a -c -f dist\AI-Quota.zip -C dist AI-Quota
)

echo.
echo  Done: %OUT%\AIQuota.exe
if defined DOZIP for %%F in (dist\AI-Quota.zip) do echo  Zip size: %%~zF bytes
if not defined NOPAUSE pause
exit /b 0

:nocsc
echo  No C# compiler found. Install "Build Tools for Visual Studio" (free, ".NET desktop build tools"):
echo  https://visualstudio.microsoft.com/downloads/  (scroll to "Tools for Visual Studio")
if not defined NOPAUSE pause
exit /b 1

:running
echo.
echo  AI Quota is still running and locks its files.
echo  Right-click its tray icon, choose Exit, then run this again.
if not defined NOPAUSE pause
exit /b 1

:failed
echo  Build failed. See the messages above.
if not defined NOPAUSE pause
exit /b 1
