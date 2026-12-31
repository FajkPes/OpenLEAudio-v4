@echo off
cd /d "%~dp0.."
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0dev\rename-to-v4.ps1"
if errorlevel 1 echo Close programs holding the project folder, including the editor, then retry.
pause
