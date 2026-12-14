@echo off
setlocal
pushd "%~dp0..\..\..\..\.."
chcp 65001 > nul
".tools\qgis\env\python.exe" -B -X utf8 "%~dp0rebuild.py"
set "result=%ERRORLEVEL%"
popd
pause
exit /b %result%
