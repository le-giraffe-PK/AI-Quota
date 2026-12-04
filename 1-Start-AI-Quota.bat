@echo off
rem Starts AI Quota. Builds it first if it has not been built yet.
cd /d "%~dp0"
if not exist "dist\AI-Quota\AIQuota.exe" (
  echo First run: building the app...
  call "%~dp0build.bat"
)
if exist "dist\AI-Quota\AIQuota.exe" (
  start "" "dist\AI-Quota\AIQuota.exe"
) else (
  echo Build failed. See the messages above.
  pause
)
