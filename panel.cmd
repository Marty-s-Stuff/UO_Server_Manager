@echo off
rem Opens the control panel (this computer only). Closing this window closes the panel; your shards keep running.
rem The browser opens a few seconds later, once the panel is listening.
set port=8793
set "here=%~dp0"
for /f %%p in ('powershell -NoProfile -Command "(Get-Content -Raw ($env:here + 'panel.json') | ConvertFrom-Json).Port" 2^>nul') do set port=%%p
start "" cmd /c "timeout /t 3 >nul & start http://127.0.0.1:%port%/"
"%~dp0host\uosm.exe" panel
