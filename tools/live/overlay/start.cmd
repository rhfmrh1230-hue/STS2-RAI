@echo off
setlocal
set "RAI_EXE=%LOCALAPPDATA%\STS2-RAI\RaiOverlay.exe"
if not exist "%RAI_EXE%" (
  wsl.exe -d Ubuntu-22.04 -- bash -c "cd ~/STS2-RAI && bash tools/live/overlay/build.sh"
  if errorlevel 1 exit /b 1
  if not exist "%LOCALAPPDATA%\STS2-RAI" mkdir "%LOCALAPPDATA%\STS2-RAI"
  for /f "delims=" %%P in ('wsl.exe -d Ubuntu-22.04 -- bash -c "wslpath -w ~/STS2-RAI/_userdata/overlay/RaiOverlay.exe"') do copy /y "%%P" "%RAI_EXE%" >nul
  if errorlevel 1 exit /b 1
)
curl.exe --noproxy "*" -fsS --max-time 2 http://127.0.0.1:8766/advice >nul 2>nul
if errorlevel 1 start "RAI Advisor" /min wsl.exe -d Ubuntu-22.04 -- bash -c "cd ~/STS2-RAI && bash tools/live/advisor.sh"
start "" "%RAI_EXE%"
