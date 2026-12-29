@echo off
cd /d "%~dp0"
if not exist "LegionPad\Native\SapientiaUsb.dll" (
  echo Downloading Lenovo SapientiaUsb.dll from Handheld Companion's repository...
  curl -fL -o "LegionPad\Native\SapientiaUsb.dll" "https://github.com/Valkirie/HandheldCompanion/raw/HEAD/HandheldCompanion/SapientiaUsb.dll"
  if errorlevel 1 (
    del "LegionPad\Native\SapientiaUsb.dll" 2>nul
    echo Could not download it. LegionPad will build without the Lenovo gyro wake.
  )
)
echo Building LegionPad (Release)...
dotnet build LegionPad.sln -c Release > build-log.txt 2>&1
type build-log.txt
echo.
if exist "LegionPad\bin\Release\net10.0-windows10.0.19041.0\win-x64\LegionPad.exe" (
  echo BUILD OK - opening the output folder
  explorer "LegionPad\bin\Release\net10.0-windows10.0.19041.0\win-x64"
) else (
  echo BUILD FAILED - see build-log.txt
)
pause
