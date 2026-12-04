# FOLIO Distribution Readiness Checklist (v1.0 MVP)

This checklist documents what the FOLIO engineering implementation has automatically verified versus the release-signing, model-acquisition, legal, and clean-VM validation steps the product owner must complete before first public distribution.

> **Packaging Note (`Architecture.md OAD-2`):** FOLIO v1.0 ships as a direct per-user WiX v4 MSI (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `--self-contained true`). Microsoft Store **MSIX** packaging submission and AppContainer capability review remain explicitly deferred to **v2**.

---

## FOLIO HAS DONE (Automated and Verified)

- [x] Local-first architecture — zero mandatory network calls during normal operation (enforced by [`BannedSymbols.txt`](../BannedSymbols.txt) and IL inspection in `Folio.SecurityTests`)
- [x] No automatic deletion of user files (enforced by `Sprint4SecurityAuditTests` scoping `File.Delete` to three audited non-user-data callsites and zero auto-delete during duplicate detection/scanning)
- [x] No silent file movement (enforced by Pre-Flight Review modal confirmation gate, `IsOrganiseEnabled` preconditions, and `BatchStatus.Approved` SQLite persistence requirement)
- [x] SHA-256 integrity verification for all file operations (pre-execution handle SHA-256 lock + post-copy SHA-256 confirmation before source cleanup or Undo restoration)
- [x] Model integrity verification before any inference (`ModelManifestLoader` constant-time `CryptographicOperations.FixedTimeEquals` failing closed on mismatch or unconfigured placeholders)
- [x] Informed consent dialog for model download (`ModelAcquisitionDialog` resolving HTTPS URLs strictly from `models/manifest.json` inside `ModelDownloadService` with permanent decline option)
- [x] Low Integrity Level `MediaWorker` isolation (`LowIntegrityGuard.Apply()` setting token mandatory RID `0x1000` verified live by `Folio.SecurityTests`, inside a 512 MB Win32 Job Object)
- [x] `DuplicateHandle` brokered file reads for Low-IL worker (`HandleBrokerServer` over `FolioHandleBroker_{AppPid}` rejecting out-of-root paths and duplicating read-only handles into `Folio.MediaWorker` PID)
- [x] DPAPI-protected `settings.json` (`SettingsProtectionService` using `ProtectedData` `DataProtectionScope.CurrentUser` verified non-plaintext on disk by `SettingsProtectionTests`)
- [x] Per-user installation (WiX v4 `Scope="perUser"` into `%LOCALAPPDATA%\Programs\FOLIO\`, `<requestedExecutionLevel level="asInvoker" />`, zero UAC elevation required)
- [x] NTFS ACL protection for all FOLIO data directories (`%LOCALAPPDATA%\FOLIO\` for `index.db`, `settings.json`, `models/`, and `logs/`)
- [x] Redacted logging (`PRIV-01` / `PRIV-02`: no file paths, usernames, or GPS strings at `INFO+` logs; exception path scrubber verified by `RedactedLoggerTests`)
- [x] GPS coordinate non-persistence verified (header EXIF parsing records `HasGpsData` boolean only; zero GPS coordinates stored or exposed)
- [x] All 7 WCAG AA contrast ratios verified in `DesignTokens.xaml` and [`Design.md`](../Design.md) (`>= 4.5:1` text, `>= 3.0:1` UI borders/focus rings)
- [x] Keyboard navigation and UIA automation names verified (`AccessibilityAuditTests`: `AutomationProperties.Name` / `LabeledBy` across all interactive `Controls/*.xaml` elements, sequential toolbar `TabIndex` including `About`, `FontSize >= 11`)
- [x] Reduced-motion animation override implemented (`FlightAnimationLogic.PartitionBatch` + `UISettings.AnimationsEnabled` check suppressing compositor flights and capping active flights at `N = 12`)
- [x] WiX per-user installer preserving user data on uninstall (`InstallerPackagingTests` confirming `Scope="perUser"` and `%LOCALAPPDATA%\FOLIO\` exclusion from `<RemoveFolder>` / `<RemoveFile>`)

---

## OWNER MUST COMPLETE BEFORE DISTRIBUTION

- [ ] Acquire SigLIP ONNX model weights (`siglip-vision-encoder.onnx` via [`docs/MODEL_ACQUISITION.md`](./MODEL_ACQUISITION.md))
- [ ] Compute category prototypes via [`tools/ComputePrototypes.py`](../tools/ComputePrototypes.py) and place `category-prototypes.bin` in `models/`
- [ ] Update [`models/manifest.json`](../models/manifest.json) with real SHA-256 values and run `dotnet test Folio.sln --filter "Category=RequiresModel"`
- [ ] Choose and register legal entity name (replace publisher placeholder in [`installer/Folio.Installer.wxs`](../installer/Folio.Installer.wxs))
- [ ] Obtain Extended Validation (EV) code signing certificate (see [`installer/CODESIGNING.md`](../installer/CODESIGNING.md))
- [ ] Run `dotnet tool install --global wix --version 4.0.5` (+ `WixToolset.UI.wixext` / `WixToolset.Util.wixext`), execute [`installer/build-installer.ps1`](../installer/build-installer.ps1), and validate via `wix msi validate .\installer\out\FOLIO-1.0.0-x64.msi`
- [ ] Sign `Folio.App.exe`, `Folio.MediaWorker.exe`, and `FOLIO-1.0.0-x64.msi` with `signtool.exe` + RFC 3161 timestamp server
- [ ] Write and review EULA (replace placeholder text in [`installer/License.rtf`](../installer/License.rtf) and [`AboutDialog.xaml`](../src/Folio.App/Controls/AboutDialog.xaml))
- [ ] Write and review Privacy Policy (explicitly covering local storage in `%LOCALAPPDATA%\FOLIO\`, zero telemetry, non-retention of GPS coordinates, and optional consented Hugging Face model download on first use)
- [ ] Run installer on a fresh Windows 10 VM (with no `.NET` SDK/runtime and no dev tools) and verify installation and app launch succeed without error
- [ ] Run the application on the fresh VM and verify the first-launch `ModelAcquisitionDialog` appears (when weights are fetched on first run) and interactive desktop walkthrough passes cleanly
- [ ] Verify Windows Defender SmartScreen behaviour on a clean VM (expect *"Unknown publisher"* warning until EV signing + SmartScreen reputation is established)
- [ ] Record and securely archive permanent `UpgradeCode` GUID `B8E4C7D2-9A51-4F3B-8C2E-7D6A1F9043E2` from [`installer/Folio.Installer.wxs`](../installer/Folio.Installer.wxs) (required for all future MSI upgrades)
- [ ] Read and accept Apache 2.0 license obligations for Google SigLIP distribution (attribution preserved in `About FOLIO`, `License.rtf`, and docs)
