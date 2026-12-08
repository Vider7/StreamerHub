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
if exist dist rmdir /s /q dist
dotnet publish WebView2DarkWindow.csproj -c Release -o dist
if errorlevel 1 goto :fail
if not exist dist\StreamerHub.exe goto :fail

echo.
echo Built: dist\StreamerHub.exe
if not exist dist\wwwroot\index.html (
  echo Note: wwwroot\index.html is missing. The dashboard will not load.
)
if not exist dist\Config.json (
  echo Note: Config.json is missing from dist.
)
if not exist dist\tools\yt-dlp.exe (
  echo Note: yt-dlp.exe is missing from dist\tools. Search and playback need it.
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
