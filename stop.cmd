@echo off
rem Saves and stops every shard, then stops the login server (everyone playing is disconnected).
for /d %%s in ("%~dp0shards\*") do "%~dp0host\uosm.exe" stop %%~nxs
"%~dp0host\uosm.exe" login stop
pause
