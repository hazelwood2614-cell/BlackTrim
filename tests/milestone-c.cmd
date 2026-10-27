@echo off
setlocal
set "ROOT=%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%	ests\milestone-c.ps1" %*
exit /b %ERRORLEVEL%
