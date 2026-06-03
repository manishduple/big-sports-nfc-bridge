# Uninstall — Gaming CRM NFC Service

## Uninstall (recommended — requests Administrator)

From the `dist` folder, run:

```
Uninstall-Gaming-Crm-Nfc-Service.cmd
```

This triggers the Windows UAC prompt and opens the uninstall wizard (including the option to remove configuration and logs).

If the MSI is not in `dist`, the script looks up the installed product from **Programs and Features** and uninstalls by product code.

## GUI uninstall

### From Start Menu

**BigSports → Gaming CRM NFC Service → Uninstall Gaming CRM NFC Service**

### From Apps & Features

1. Open **Settings → Apps → Installed apps**
2. Select **Gaming CRM NFC Service** (Publisher: BigSports)
3. Click **Uninstall**
4. When prompted: **Do you also want to remove configuration files and logs?**
   - **Yes** — deletes `appsettings.json` and `C:\ProgramData\GamingCRM`
   - **No** — preserves configuration and logs for reinstall

## Silent uninstall

```powershell
# Preserve config and logs
msiexec /x {ProductCode} /qn

# Remove config and logs
msiexec /x {ProductCode} /qn REMOVECONFIGANDLOGS=1
```

Replace `{ProductCode}` with the product GUID from the registry or your deployment tooling.

## What is removed

Always removed:

- Windows Service `GamingCRMNFCService`
- Program Files under `C:\Program Files\Gaming CRM\NFC Service`
- Start Menu shortcuts
- Firewall rules (WebSocket inbound / service outbound)
- Programs and Features entry
- Installer registry entries

Removed only when **Remove configuration and logs** is selected:

- `C:\Program Files\Gaming CRM\NFC Service\appsettings.json`
- `C:\ProgramData\GamingCRM\Logs` and parent folder

## Manual cleanup (if uninstall fails)

```powershell
sc stop GamingCRMNFCService
sc delete GamingCRMNFCService

netsh advfirewall firewall delete rule name="Gaming CRM NFC Service (WebSocket Inbound)"
netsh advfirewall firewall delete rule name="Gaming CRM NFC Service (Outbound)"

Remove-Item "C:\Program Files\Gaming CRM\NFC Service" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item "C:\ProgramData\GamingCRM" -Recurse -Force -ErrorAction SilentlyContinue
```

