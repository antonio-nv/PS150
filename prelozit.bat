@echo off
rem Prelozi PS150.UI.Windows i PS150.Analyzer (Release) bez Visual Studia,
rem primo do C:\DOS\PS150\UI.Windows a C:\DOS\PS150\Analyzer - nemusi se tedy
rem resit "Set as Startup Project" ve Visual Studiu, prelozi se oba najednou.
rem Potrebuje .NET SDK (prikaz dotnet). settings.json a slozky libvlc/OP2/SF2
rem (ty jsou uz jen pod UI.Windows) zustanou nedotcene.
cd /d C:\projekty_C\PS150

rem Zavre bezici PS150, jinak jsou exe a dll zamcene.
taskkill /f /im PS150.UI.Windows.exe >nul 2>&1
taskkill /f /im PS150.Analyzer.exe >nul 2>&1

set CHYBA=0

echo.
echo === PS150.UI.Windows ===
dotnet build PS150.UI.Windows\PS150.UI.Windows.csproj -c Release -o C:\DOS\PS150\UI.Windows
if %ERRORLEVEL% NEQ 0 (
  echo.
  echo CHYBA prekladu PS150.UI.Windows.
  set CHYBA=1
) else (
  echo.
  echo Hotovo: C:\DOS\PS150\UI.Windows
)

echo.
echo === PS150.Analyzer ===
dotnet build PS150.Analyzer\PS150.Analyzer.csproj -c Release -o C:\DOS\PS150\Analyzer
if %ERRORLEVEL% NEQ 0 (
  echo.
  echo CHYBA prekladu PS150.Analyzer.
  set CHYBA=1
) else (
  echo.
  echo Hotovo: C:\DOS\PS150\Analyzer
)

echo.
if %CHYBA% EQU 0 (
  echo Vse v poradku.
) else (
  echo Alespon jeden z prekladu skoncil chybou - viz hlasky vyse.
)
pause
