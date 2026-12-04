# FOLIO WiX v4 Direct Distribution Installer

This folder defines the per-user (`Scope="perUser"`, zero UAC elevation required) WiX v4 `.msi` installer for direct distribution on Windows 10/11 machines without requiring a prior `.NET` or Windows App Runtime installation.

## Owner Machine Prerequisites

WiX v4 CLI is **not installed in automated CI/agent sandboxes** (`dotnet tool install --global wix` is executed by the owner on the release packaging machine):

```powershell
dotnet tool install --global wix --version 4.0.5
wix extension add WixToolset.UI.wixext/4.0.5
wix extension add WixToolset.Util.wixext/4.0.5
```

## Building `FOLIO-1.0.0-x64.msi`

From the repository root:

```powershell
.\installer\build-installer.ps1
```

`build-installer.ps1` performs a self-contained `win-x64` Release publish (`--self-contained true` with `WindowsAppSDKSelfContained=true`), validates required payloads (`Folio.App.exe`, `Folio.MediaWorker.exe`, `models/manifest.json`), builds `installer/out/FOLIO-1.0.0-x64.msi`, and prints its SHA-256 checksum.

To validate the MSI database against ICE checks on the owner machine after building:

```powershell
wix msi validate .\installer\out\FOLIO-1.0.0-x64.msi
```

## Important Packaging Guarantees

- **Install Location:** `%LOCALAPPDATA%\Programs\FOLIO\` (no admin rights required).
- **Preserved User Data on Uninstall:** `%LOCALAPPDATA%\FOLIO\` (`index.db`, DPAPI-encrypted `settings.json`, downloaded `models/`, and `logs/`) is explicitly **never removed** on uninstall or upgrade.
- **Stable `UpgradeCode`:** `B8E4C7D2-9A51-4F3B-8C2E-7D6A1F9043E2` (recorded in `Architecture.md`; never change across releases).
- **Pre-Release Owner Tasks:** Replace placeholder `[FOLIO LEGAL ENTITY NAME]` / `License.rtf` text and sign binaries/MSI per `installer/CODESIGNING.md`.
