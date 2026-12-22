@echo off
rem Starts UO Shard Manager: the login server, every shard you've made, and the control panel.
rem The login server and shards keep running after this window closes; the panel closes with it.
rem Setup builds the host; without it nothing here can start, and the browser would open a dead page.
if not exist "%~dp0host\uosm.exe" (
  echo Run setup.cmd first, then start.cmd again.
  pause
  exit /b 1
)
"%~dp0host\uosm.exe" login start
for /d %%s in ("%~dp0shards\*") do "%~dp0host\uosm.exe" start %%~nxs
echo.
echo UO Shard Manager is running. The control panel opens in your browser.
echo Closing this window closes only the panel: your shards and the login server keep running.
echo To stop everything, double-click stop.cmd.
echo.
call "%~dp0panel.cmd"
