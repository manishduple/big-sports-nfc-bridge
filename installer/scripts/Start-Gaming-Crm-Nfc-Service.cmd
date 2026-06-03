@echo off
setlocal

echo Starting Gaming CRM NFC Service (GamingCRMNFCService)...
echo Requires Administrator privileges.
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator approval...
    powershell -NoProfile -ExecutionPolicy Bypass -Command ^
      "Start-Process cmd -ArgumentList '/c \"\"%~f0\"\"' -Verb RunAs -Wait"
    exit /b %errorlevel%
)

net start GamingCRMNFCService
if %errorlevel% equ 0 (
    echo Service started successfully.
    sc query GamingCRMNFCService
) else (
    echo Failed to start. Check logs in C:\ProgramData\GamingCRM\Logs
    pause
)
exit /b %errorlevel%
