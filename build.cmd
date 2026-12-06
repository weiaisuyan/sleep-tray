@echo off
cd /d "%~dp0"
rem Build sleep-tray.exe (requires .NET Framework 4.x, built into Win10/11)
rem app.ico is embedded twice: as the exe icon (Explorer/shortcut) and as a resource (tray icon at runtime)
"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ ^
  /win32icon:app.ico /win32manifest:app.manifest /resource:app.ico,app.ico ^
  /out:sleep-tray.exe sleep-tray.cs
if %errorlevel%==0 (
  echo [OK] sleep-tray.exe generated
) else (
  echo [FAIL] build failed
)