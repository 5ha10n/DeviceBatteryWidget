@echo off
rem Build DeviceBatteryWidget as a single exe (.NET 10 SDK required)
setlocal
cd /d %~dp0
dotnet publish src\DeviceBatteryWidget\DeviceBatteryWidget.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
if errorlevel 1 (
  echo.
  echo Build failed. Please copy the error above and send it.
  pause
  exit /b 1
)
echo.
echo Done: publish\DeviceBatteryWidget.exe
echo Run it to start the tray widget at the bottom-right of the desktop.
pause
