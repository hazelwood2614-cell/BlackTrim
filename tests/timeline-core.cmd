@echo off
rem Run the Milestone A timeline-core suite. Paths are quoted: this project lives in a path with spaces.
setlocal
set "ROOT=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%timeline-core.ps1"
exit /b %ERRORLEVEL%
