@echo off
setlocal EnableDelayedExpansion
set "MSI="

for /f "delims=" %%F in ('dir /b /o-d "%~dp0GamingCrmNfcService-*-win-x64.msi" 2^>nul') do (
    set "MSI=%~dp0%%F"
    goto :msi_found
)

:msi_found
if not defined MSI (
    echo No GamingCrmNfcService MSI found in %~dp0
    echo Build one with: installer\scripts\build-installer.ps1
    pause
    exit /b 1
)

echo Installing Gaming CRM NFC Service...
echo Using: %MSI%
echo Requires Administrator privileges.
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator approval...
    powershell -NoProfile -ExecutionPolicy Bypass -Command ^
      "Start-Process msiexec -ArgumentList '/i \"\"%MSI%\"\"' -Verb RunAs -Wait"
    exit /b %errorlevel%
)

msiexec /i "%MSI%"
exit /b %errorlevel%
