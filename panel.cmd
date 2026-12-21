@echo off
rem Opens the control panel (this computer only). Closing this window closes the panel; your shards keep running.
rem The browser opens a few seconds later, once the panel is listening.
start "" cmd /c "timeout /t 3 >nul & start http://127.0.0.1:8793/"
"%~dp0host\uosm.exe" panel
