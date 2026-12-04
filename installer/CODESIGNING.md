# FOLIO Code Signing Preparation Guide

This guide prepares the product owner to digitally sign `Folio.App.exe` and `FOLIO-1.0.0-x64.msi` prior to public direct distribution outside the Microsoft Store. **CI does not sign binaries automatically.**

---

## 1. Why Code Signing Matters (Windows Defender SmartScreen)

- Distributing an unsigned `.exe` / `.msi` causes **Windows Defender SmartScreen** to display a *"Windows protected your PC — Unknown publisher"* blocking screen on fresh Windows 10/11 machines.
- Installing an unverified package also leaves users without cryptographic proof that neither `Folio.App.exe`, `Folio.MediaWorker.exe`, nor the MSI installer was tampered with in transit.

---

## 2. Recommended Certificate Type

- **Extended Validation (EV) Code Signing Certificate** (hardware token / HSM or cloud-backed Azure Trusted Signing / FIPS 140-2 key) issued by a Certificate Authority trusted by Microsoft Root Program & SmartScreen:
  - **DigiCert**
  - **Sectigo**
  - **GlobalSign**
- Note: An EV certificate provides immediate SmartScreen reputation compared to a standard Organization Validation (OV) certificate, though brand-new certificates still require clean download history before prompts vanish completely.

---

## 3. Recommended RFC 3161 Timestamp Servers

Always supply a timestamp URL so signatures remain valid after certificate expiration:

- **DigiCert:** `http://timestamp.digicert.com`
- **Sectigo:** `http://timestamp.sectigo.com`

---

## 4. `signtool.exe` Commands (Owner Release Step)

Run from a Windows SDK Developer Command Prompt (or PowerShell where Windows SDK `10.0.26100.0` `signtool.exe` is on `PATH`) after building self-contained artifacts and before distributing:

1. **Sign primary application & sandbox worker binaries in the publish directory before packing MSI:**

```powershell
$publishDir = ".\src\Folio.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\publish"

signtool.exe sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /v `
  /sha1 "<YOUR_EV_CERT_THUMBPRINT>" `
  "$publishDir\Folio.App.exe" `
  "$publishDir\Folio.MediaWorker.exe"
```

2. **Rebuild and sign the `.msi` installer (`FOLIO-1.0.0-x64.msi`):**

```powershell
.\installer\build-installer.ps1

signtool.exe sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /v `
  /sha1 "<YOUR_EV_CERT_THUMBPRINT>" `
  /d "FOLIO" `
  ".\installer\out\FOLIO-1.0.0-x64.msi"
```

3. **Verify signatures:**

```powershell
signtool.exe verify /pa /v "$publishDir\Folio.App.exe"
signtool.exe verify /pa /v ".\installer\out\FOLIO-1.0.0-x64.msi"
```
