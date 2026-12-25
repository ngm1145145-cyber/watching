@echo off
REM ============================================================================
REM  Watching - install the self-signed code signing certificate
REM
REM  Installs Watching's own certificate into the LOCAL MACHINE stores:
REM      * Trusted Root Certification Authorities
REM      * Trusted Publishers
REM  Both are needed for Windows to show a verified publisher on signed exes.
REM
REM  Usage:  double click, or right click -> "Run as administrator"
REM          install-cert.bat -Force     (regenerate the certificate first)
REM          install-cert.bat -ExportCerTo dist\WatchingServer
REM
REM  Removes nothing. To uninstall use uninstall-cert.bat.
REM ============================================================================
setlocal

set "SCRIPT=%~dp0make-codesign-cert.ps1"
if not exist "%SCRIPT%" (
    echo [ERROR] make-codesign-cert.ps1 is missing next to this .bat file.
    pause
    exit /b 1
)

REM ---- already elevated? ----
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Asking for administrator rights via UAC...
    if "%~1"=="" (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    ) else (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs -ArgumentList '%*'"
    )
    exit /b 0
)

echo Installing the Watching code signing certificate...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -Install %*
set "RC=%errorlevel%"
echo.
if not "%RC%"=="0" (
    echo [FAILED] exit code %RC%. See the messages above.
) else (
    echo [DONE] Nobody will see "unknown publisher" for Watching on this PC anymore.
)
echo.
pause
exit /b %RC%
