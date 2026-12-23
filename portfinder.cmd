@echo off
rem Finds open ports on this computer and puts them in uosm.json. Run setup.cmd afterwards to apply them.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\portfinder.ps1"
pause
