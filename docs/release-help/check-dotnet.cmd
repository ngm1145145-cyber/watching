@echo off
setlocal enabledelayedexpansion
echo ============================================
echo   .NET Framework 4.x  check  (for Win7 build)
echo ============================================
echo.
set "KEY=HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"
set "REL="
for /f "tokens=3" %%a in ('reg query "%KEY%" /v Release 2^>nul ^| find "Release"') do set "REL=%%a"

if not defined REL (
    echo   NOT INSTALLED
    echo.
    echo   No .NET Framework 4.x found on this machine.
    echo   Install .NET Framework 4.8 for Windows 7 SP1 first:
    echo       https://dotnet.microsoft.com/download/dotnet-framework/net48
    goto :end
)

echo   Release = %REL%
echo.
if %REL% GEQ 528040 (
    echo   OK : .NET Framework 4.8 or newer is installed. The Win7 build can run.
) else if %REL% GEQ 461808 (
    echo   TOO OLD : 4.7.x. Please upgrade to 4.8.
) else if %REL% GEQ 460798 (
    echo   TOO OLD : 4.6.x. Please upgrade to 4.8.
) else if %REL% GEQ 393295 (
    echo   TOO OLD : 4.6. Please upgrade to 4.8.
) else (
    echo   TOO OLD : 4.5.x or older. Please upgrade to 4.8.
)
echo.
echo   Reference: 528040 = 4.8   533320 = 4.8.1
echo              461808 = 4.7.2 460798 = 4.6.2  393295 = 4.6

:end
echo.
pause
