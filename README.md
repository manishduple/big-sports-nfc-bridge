# Gaming CRM NFC Service

Production .NET 8 Windows Service that bridges USB NFC readers to the Gaming CRM browser UI via a local WebSocket server on port **9000**.

## Project layout

```
NfcBridgeAgent/
├── GamingCrmNfcService.csproj    # Worker service
├── Program.cs                    # Windows Service host
├── NfcBridgeWorker.cs            # WebSocket + PC/SC bridge
├── NfcTagReader.cs               # NTAG / NDEF band number reader
├── appsettings.json              # ServerUrl, DeviceId, LocationId
├── Assets/app.ico
├── installer/
│   ├── wix/                      # WiX Toolset v5 MSI
│   ├── scripts/
│   │   ├── build-installer.ps1
│   │   ├── Install-Gaming-Crm-Nfc-Service.cmd
│   │   ├── Start-Gaming-Crm-Nfc-Service.cmd
│   │   └── Uninstall-Gaming-Crm-Nfc-Service.cmd
│   └── assets/                   # License, wizard images
└── docs/
    ├── INSTALL.md
    ├── UPGRADE.md
    └── UNINSTALL.md
```

## Quick start (development)

```powershell
dotnet run --project GamingCrmNfcService.csproj
```

## Build production installer

```powershell
.\installer\scripts\build-installer.ps1
```

See [docs/INSTALL.md](docs/INSTALL.md) for installation, [docs/UPGRADE.md](docs/UPGRADE.md) for upgrades, and [docs/UNINSTALL.md](docs/UNINSTALL.md) for removal.

## Service details

| Setting | Value |
|---------|-------|
| Service name | `GamingCRMNFCService` |
| Display name | Gaming CRM NFC Service |
| Publisher | BigSports |
| Install path | `C:\Program Files\Gaming CRM\NFC Service` |
| Logs | `C:\ProgramData\GamingCRM\Logs` |
| WebSocket | `ws://localhost:9000` |

## Service installation (manual reference)

```powershell
sc create GamingCRMNFCService binPath= "C:\Program Files\Gaming CRM\NFC Service\GamingCrmNfcService.exe" start= auto DisplayName= "Gaming CRM NFC Service"
sc description GamingCRMNFCService "NFC Scanner Bridge Service for Gaming CRM"
sc failure GamingCRMNFCService reset=86400 actions=restart/60000/restart/60000/restart/60000
sc start GamingCRMNFCService
```

The MSI installer performs these steps automatically.
