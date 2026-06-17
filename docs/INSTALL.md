# Install — Gaming CRM NFC Service

## Prerequisites

- Windows 10 or Windows 11 (64-bit)
- **Administrator privileges** (required)
- USB NFC reader with Windows PC/SC drivers installed

The MSI packages a **self-contained** .NET 8 build; no separate .NET runtime install is required.

## Install (recommended — requests Administrator)

**Do not double-click the MSI directly** if you are not already running as Administrator.

From the `dist` folder, run:

```
Install-Gaming-Crm-Nfc-Service.cmd
```

This triggers the Windows UAC prompt ("Do you want to allow this app to make changes?") and then starts the setup wizard.

Alternatively, right-click the MSI → **Run as administrator**.

## Build the installer

From the repository root:

```powershell
.\installer\scripts\build-installer.ps1
```

Output (in `dist`):

- MSI: `GamingCrmNfcService-{version}-win-x64.msi` (latest build only)
- `Install-Gaming-Crm-Nfc-Service.cmd` — UAC admin install launcher
- `Start-Gaming-Crm-Nfc-Service.cmd` — start `GamingCRMNFCService` after install
- `Uninstall-Gaming-Crm-Nfc-Service.cmd` — UAC admin uninstall launcher

## Interactive installation

1. Run `Install-Gaming-Crm-Nfc-Service.cmd` or the MSI as Administrator.
2. Accept the license agreement.
3. Confirm the install directory (default: `C:\Program Files\Gaming CRM\NFC Service`).
4. Enter:
   - **Device ID** — required station identifier (for logs/telemetry)
   - **Location ID** — optional location identifier

   **Note:** This service only exposes a local WebSocket on port **9000** for the browser NFC scanner. It does **not** connect to the CRM backend. Configure the CRM URL in the admin or kiosk web app (`NEXT_PUBLIC_API_BASE_URL` or same-origin bootstrap from the CRM host).
5. Complete the wizard.

The installer will:

- Copy service files to Program Files
- Write `appsettings.json`
- Create `C:\ProgramData\GamingCRM\Logs`
- Register and start `GamingCRMNFCService`
- Configure automatic service recovery (restart on failure)
- Add firewall rules for WebSocket port **9000**
- Create Start Menu shortcuts under **BigSports → Gaming CRM NFC Service**

## Silent installation

```powershell
msiexec /i "dist\GamingCrmNfcService-1.0.0-win-x64.msi" /qn `
  DEVICEID="station-01" `
  LOCATIONID="arcade-floor-a"
```

## Verify installation

```powershell
Get-Service GamingCRMNFCService
sc query GamingCRMNFCService
Test-NetConnection -ComputerName localhost -Port 9000
Get-ChildItem "C:\ProgramData\GamingCRM\Logs"
```

Expected service state: **Running**, start type **Automatic**.

## CRM browser integration

The CRM NFC UI connects to `ws://localhost:9000` by default (`NEXT_PUBLIC_NFC_WEBSOCKET_URL`).

## Troubleshooting

| Issue | Action |
|-------|--------|
| Service will not start | Check `C:\ProgramData\GamingCRM\Logs\nfc-service-*.log` |
| Port 9000 in use | Stop conflicting process or change `WebSocket:Port` in `appsettings.json` |
| Reader not detected | Verify PC/SC reader in Device Manager; run as service under LocalSystem |
| Install requires admin | Run `Install-Gaming-Crm-Nfc-Service.cmd` or right-click MSI → Run as administrator |
| Service installed but Stopped | Run `Start-Gaming-Crm-Nfc-Service.cmd` as Administrator |

## Manual service commands

```powershell
sc start GamingCRMNFCService
sc stop GamingCRMNFCService
sc qc GamingCRMNFCService
```
