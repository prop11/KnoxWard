@echo off
cd /d "%~dp0"
if exist "KnoxWard.exe" (
    start "" "%~dp0KnoxWard.exe"
    exit /b
)
if exist "dist\KnoxWard\KnoxWard.exe" (
    start "" "%~dp0dist\KnoxWard\KnoxWard.exe"
    exit /b
)
echo Extract the KnoxWard Windows release, then open KnoxWard.exe.
exit /b 1
