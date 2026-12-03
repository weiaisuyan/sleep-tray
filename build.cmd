@echo off
rem Build sleep-tray.exe (requires .NET Framework 4.x, built into Win10/11)
"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /out:sleep-tray.exe sleep-tray.cs
if %errorlevel%==0 (
  echo [OK] sleep-tray.exe generated
) else (
  echo [FAIL] build failed
)