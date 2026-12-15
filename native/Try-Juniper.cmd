@echo off
setlocal
echo Use an empty Revit 2027 Imperial Multi-discipline project with the L1 architectural plan active.
echo Previewing two stories, a stair, finishes, a gable and a canopy. This window will stay open until you close the preview.
powershell.exe -NoProfile -STA -File "%~dp0Test-House.ps1" -Example Juniper -ReviewBuild
set "result=%errorlevel%"
pause
exit /b %result%
