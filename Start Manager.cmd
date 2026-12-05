@echo off
set "app=%~dp0libs\"
if not exist "%app%KnoxWard.dll" set "app=%~dp0dist\KnoxWard\libs\"
if not exist "%app%runtime\dotnet.exe" (
    echo Extract the whole KnoxWard ZIP first, then open KnoxWard.cmd from the extracted folder.
    pause
    exit /b 1
)
start "KnoxWard" /min /d "%app%." "%app%runtime\dotnet.exe" "%app%KnoxWard.dll" %*
