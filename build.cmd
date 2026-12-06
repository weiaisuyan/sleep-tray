@echo off
cd /d "%~dp0"
rem Build sleep-tray.exe (requires .NET Framework 4.x, built into Win10/11)
rem app.ico is embedded twice: as the exe icon (Explorer/shortcut) and as a resource (tray icon at runtime)
rem Output goes to %TEMP%\build\sleep-tray (build artifacts do not belong in the repo)
set "OUT=%TEMP%\build\sleep-tray"
if not exist "%OUT%" mkdir "%OUT%"
"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ ^
  /win32icon:app.ico /win32manifest:app.manifest /resource:app.ico,app.ico ^
  /out:"%OUT%\sleep-tray.exe" sleep-tray.cs
if %errorlevel%==0 (
  echo [OK] %OUT%\sleep-tray.exe
) else (
  echo [FAIL] build failed
  exit /b 1
)
