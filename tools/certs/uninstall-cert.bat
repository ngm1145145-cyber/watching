@echo off
REM ============================================================================
REM  Watching - uninstall the self-signed code signing certificate
REM
REM  Removes the certificate from BOTH LocalMachine stores
REM      (Trusted Root Certification Authorities + Trusted Publishers)
REM  and from the CurrentUser copies, then asks nothing else.
REM
REM  Usage:  double click, or right click -> "Run as administrator"
REM          uninstall-cert.bat -Force   (also delete the local pfx/cer/key files)
REM          uninstall-cert.bat -Thumbprint <thumbprint>
REM ============================================================================
setlocal

set "SCRIPT=%~dp0make-codesign-cert.ps1"
if not exist "%SCRIPT%" (
    echo [ERROR] make-codesign-cert.ps1 is missing next to this .bat file.
    pause
    exit /b 1
)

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

echo Removing the Watching code signing certificate...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -Remove %*
set "RC=%errorlevel%"
echo.
if not "%RC%"=="0" (
    echo [FAILED] exit code %RC%. See the messages above.
) else (
    echo [DONE] Already signed exes will show "unknown publisher" on this PC again.
)
echo.
pause
exit /b %RC%
