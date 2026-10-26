@echo off
setlocal
set "ROOT=%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\tests\validate.ps1" %*
exit /b %ERRORLEVEL%
