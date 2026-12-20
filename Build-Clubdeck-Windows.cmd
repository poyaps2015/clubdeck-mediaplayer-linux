@echo off
setlocal
cd /d "%~dp0"
echo Clubdeck Media Player 8.3 + Always-On Ping Monitor 0.8.15 - Windows x64 build
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET SDK not found. Install .NET 8 SDK first:
  echo https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Clubdeck-Windows.ps1"
if errorlevel 1 (
  echo.
  echo Build failed. Read the error above.
  pause
  exit /b 1
)
echo.
echo Build completed. See the release folder and ZIP in this directory.
pause
