@echo off
setlocal
rem Build and launch the prototype. Paths are quoted: this project lives under a path with spaces.
set "ROOT=%~dp0"
set "APP=%ROOT%src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe"

pushd "%ROOT%src\ReaVideoTrim"
dotnet build -c Release --nologo
if errorlevel 1 (
    echo.
    echo Build failed. Nothing was launched.
    popd
    exit /b 1
)
popd

if not exist "%APP%" (
    echo Build reported success but "%APP%" is missing.
    exit /b 1
)

start "" "%APP%"
exit /b 0
