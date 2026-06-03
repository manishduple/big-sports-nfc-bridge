# Upgrade — Gaming CRM NFC Service

## Standard upgrade (recommended)

1. Download the newer MSI (e.g. `GamingCrmNfcService-1.1.0-win-x64.msi`).
2. Run the MSI as Administrator on the target machine.
3. The installer will:
   - Detect the existing installation via `UpgradeCode`
   - Stop `GamingCRMNFCService`
   - Replace binaries in `C:\Program Files\Gaming CRM\NFC Service`
   - **Preserve** existing `appsettings.json` (NeverOverwrite)
   - Restart the service

## Configuration during upgrade

- If you enter new values on the configuration screen, the installer merges them into the existing `appsettings.json`.
- Empty fields leave existing non-empty values unchanged.
- To change configuration without reinstalling, edit:

  `C:\Program Files\Gaming CRM\NFC Service\appsettings.json`

  Then restart the service:

  ```powershell
  Restart-Service GamingCRMNFCService
  ```

## Silent upgrade

```powershell
msiexec /i "GamingCrmNfcService-1.1.0-win-x64.msi" /qn
```

Omit `SERVERURL`, `DEVICEID`, and `LOCATIONID` to preserve current configuration.

## Repair

Reinstall the same version to repair missing files or service registration:

```powershell
msiexec /fa {ProductCode}
```

Find `{ProductCode}` in Registry:

`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\`

Or use **Apps & Features → Gaming CRM NFC Service → Modify → Repair**.

## Downgrade

Downgrading to an older MSI version is blocked by default. Uninstall the current version first, then install the older MSI.

## Version numbering

Update `Version` in `GamingCrmNfcService.csproj` and the WiX `Package` `@Version` attribute before building a new release MSI.
