@echo off
rem Updates UO Shard Manager to its newest release (asks first). "update.cmd rollback" goes back to the version before.
rem All on one line: the update replaces this file while it runs, and cmd reads a script line by line.
if /i "%~1"=="rollback" (powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\update.ps1" -Rollback & pause & exit /b) else (powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\update.ps1" & pause & exit /b)
