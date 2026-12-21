@echo off
cd /d "%~dp0"

echo Building web UI...
pushd web
call npm install --no-audit --no-fund >nul 2>&1
call npm run build
if errorlevel 1 goto :fail
popd

echo.
echo Publishing self-contained single-file app...
set CFG_BACKUP=
set CFG_SRC=
if exist dist\Config.json set CFG_SRC=dist\Config.json
if not defined CFG_SRC if exist Config.json set CFG_SRC=Config.json
if defined CFG_SRC (
  copy /y "%CFG_SRC%" "%TEMP%\StreamerHub.Config.backup.json" >nul
  set CFG_BACKUP=1
)
if exist dist rmdir /s /q dist
dotnet publish WebView2DarkWindow.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
if errorlevel 1 goto :fail
if "%CFG_BACKUP%"=="1" (
  if not exist dist mkdir dist
  copy /y "%TEMP%\StreamerHub.Config.backup.json" dist\Config.json >nul
)
if not exist dist\StreamerHub.exe goto :fail

echo.
echo Built: dist\StreamerHub.exe
if not exist dist\wwwroot\index.html (
  echo Note: wwwroot\index.html is missing. The dashboard will not load.
)
if not exist dist\Config.json (
  echo Note: Config.json is missing from dist.
)

if not exist dist\tools\mpv\mpv.exe (
  echo Note: mpv.exe is missing from dist\tools\mpv. Music playback needs it.
)
echo Run dist\StreamerHub.exe on Windows with WebView2 Runtime installed.
pause
exit /b 0

:fail
if /i "%cd%"=="%~dp0web" popd
echo Build failed - see messages above.
pause
exit /b 1
