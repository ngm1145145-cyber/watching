@echo off
setlocal enabledelayedexpansion
echo ==========================================
echo   .NET 10 Desktop Runtime check (Win10/11)
echo ==========================================
echo.
where dotnet >nul 2>nul
if errorlevel 1 (
    echo   dotnet NOT FOUND
    echo.
    echo   This package needs the .NET 10 Desktop Runtime (x64).
    echo   Download: https://dotnet.microsoft.com/download/dotnet/10.0
    echo   ^(choose "Windows Desktop Runtime" x64^)
    echo.
    echo   Tip: if you don't want to install anything, use the
    echo        "selfcontained" zip of the same version instead.
    goto :end
)

echo   Installed runtimes:
dotnet --list-runtimes 2>nul | findstr /i "Microsoft.WindowsDesktop.App 10."
echo.
dotnet --list-runtimes 2>nul | findstr /i /c:"Microsoft.WindowsDesktop.App 10." >nul
if errorlevel 1 (
    echo   NOT FOUND : .NET 10 Desktop Runtime is missing.
    echo   Download : https://dotnet.microsoft.com/download/dotnet/10.0
) else (
    echo   OK : .NET 10 Desktop Runtime is installed.
)

:end
echo.
pause
