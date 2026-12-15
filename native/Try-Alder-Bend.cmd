@echo off
setlocal
echo Open a new unsaved Revit 2027 project with the L1 architectural floor plan active.
echo Building a temporary preview. This window will stay open until you close the preview.
powershell.exe -NoProfile -STA -File "%~dp0Test-House.ps1" -Example Alder-Bend -ReviewBuild
set "result=%errorlevel%"
pause
exit /b %result%
