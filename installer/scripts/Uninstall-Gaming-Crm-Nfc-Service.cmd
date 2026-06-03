@echo off
setlocal EnableDelayedExpansion
set "MSI="
set "PRODUCT="

for /f "delims=" %%F in ('dir /b /o-d "%~dp0GamingCrmNfcService-*-win-x64.msi" 2^>nul') do (
    set "MSI=%~dp0%%F"
    goto :msi_found
)

:msi_found
if not defined MSI goto :lookup_product

echo Uninstalling Gaming CRM NFC Service...
echo Using MSI: %MSI%
echo Requires Administrator privileges.
echo.
goto :run_uninstall

:lookup_product
echo No MSI in %~dp0 — looking up installed product...
for /f "usebackq delims=" %%G in (`powershell -NoProfile -Command ^
  "$paths = @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*');" ^
  "Get-ChildItem $paths -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath } |" ^
  "Where-Object { $_.DisplayName -eq 'Gaming CRM NFC Service' } |" ^
  "Select-Object -ExpandProperty PSChildName -First 1"`) do set "PRODUCT=%%G"

if not defined PRODUCT (
    echo Gaming CRM NFC Service is not installed, or could not be found in Programs and Features.
    pause
    exit /b 1
)

echo Uninstalling Gaming CRM NFC Service...
echo Product code: %PRODUCT%
echo Requires Administrator privileges.
echo.

:run_uninstall
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator approval...
    if defined MSI (
        powershell -NoProfile -ExecutionPolicy Bypass -Command ^
          "Start-Process msiexec -ArgumentList '/x \"\"%MSI%\"\"' -Verb RunAs -Wait"
    ) else (
        powershell -NoProfile -ExecutionPolicy Bypass -Command ^
          "Start-Process msiexec -ArgumentList '/x %PRODUCT%' -Verb RunAs -Wait"
    )
    exit /b %errorlevel%
)

if defined MSI (
    msiexec /x "%MSI%"
) else (
    msiexec /x %PRODUCT%
)
exit /b %errorlevel%
