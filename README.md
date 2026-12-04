# FOLIO

**Local-first, privacy-focused Windows 10/11 desktop media organisation application.**

FOLIO scans user-authorised folders, identifies files by binary magic bytes rather than untrusted filename extensions, isolates native image decoding inside a Low-Integrity sandbox worker (`Folio.MediaWorker.exe`), classifies photos locally via ONNX Runtime (`SigLIP` vision embeddings + prototype cosine similarity) and videos by container duration, detects exact SHA-256 duplicates without ever auto-deleting user files, and executes preview-approved Copy/Move batches backed by a durable SQLite WAL operation journal with batch Undo.

> **Target Platform:** Windows 10 (build `19041`+) and Windows 11 (`x64` / `arm64`) built on `.NET 10` (`net10.0-windows10.0.19041.0`) and `WinUI 3` (Windows App SDK `2.7.0`).

---

## Table of Contents

1. [Executive Summary & Visual Preview](#1-executive-summary--visual-preview)
2. [Core Features & Capabilities](#2-core-features--capabilities)
3. [System Architecture & Tech Stack](#3-system-architecture--tech-stack)
4. [Prerequisites](#4-prerequisites)
5. [Installation & Local Setup](#5-installation--local-setup)
6. [Environment Variables & Configuration](#6-environment-variables--configuration)
7. [Running the Application](#7-running-the-application)
8. [Core Interfaces, UI Routes & IPC Protocol](#8-core-interfaces-ui-routes--ipc-protocol)
9. [Data Model & Storage](#9-data-model--storage)
10. [Testing & Verification Guide](#10-testing--verification-guide)
11. [Troubleshooting & Common Pitfalls](#11-troubleshooting--common-pitfalls)
12. [Deployment & Known Limitations](#12-deployment--known-limitations)

---

## 1. Executive Summary & Visual Preview

### What Problem FOLIO Solves
Sorting years of mixed camera imports, phone dumps, screenshots, video clips, and documents on Windows typically forces an unwanted trade-off between:
- **Cloud photo sorters** that upload private photos and EXIF/GPS metadata to third-party servers.
- **Manual Windows Explorer sorting** or brittle scripts that risk silent filename overwrites, interrupted cross-drive moves, and unrecoverable accidental deletions.
- **Extension-only tools** that miss byte-identical duplicates across folders or misroute spoofed extensions (e.g., a `.pdf` renamed `.jpg`).

FOLIO keeps all indexing, hashing, pixel decoding, and neural inference **100% on-device** under standard user (`asInvoker`) Windows privileges, enforces a strict **zero-overwrite, journal-first** execution engine, and requires explicit user pre-flight approval before mutating any file on disk.

### Who It Is Built For
- **Privacy-conscious archivists & hobbyist photographers** sorting large local photo/screenshot libraries without cloud lock-in or telemetry.
- **Videographers & creators** separating short clips, B-roll, long takes, and stills non-destructively with verifiable SHA-256 integrity and batch rollback.
- **Security/QA reviewers** auditing desktop file-safety boundaries, Win32 reparse-point guards, Low-IL process isolation, and transactional state machines.

### Live Demo & Screenshots
FOLIO is a native Windows desktop application (no hosted web demo).

- **Built-in Demo Mode:** Click **Demo** in the top toolbar to view 5 synthetic sample cards in isolation without touching user folders or `index.db` (see [Known Limitations](#12-deployment--known-limitations) regarding `Replay` animations).
- **Screenshots Placeholder:**
  - *Main Light-Table Workspace (3-panel layout: `CategoryCardsPanelControl` | `ThumbnailGridControl` | `FilesSummaryPanelControl`)* — `TODO: Add captured screenshot after owner VM walkthrough`
  - *Pre-Flight Review Modal (`PreFlightReviewDialog`)* — `TODO: Add captured screenshot`
  - *First-Launch Model Consent Dialog (`ModelAcquisitionDialog`)* — `TODO: Add captured screenshot`

---

## 2. Core Features & Capabilities

Every implemented capability maps directly to its responsible project and module:

- **User-Authorised Recursive Scanning & Cycle/Symlink Guard**
  - Opens folders strictly selected via Windows `FolderPicker`, rejects NTFS junctions/symlinks by default (`FILE_FLAG_OPEN_REPARSE_POINT`), excludes system/dev folders (`$RECYCLE.BIN`, `System Volume Information`, `$SysReset`, `Recovery`, `.git`, `node_modules`), skips access-denied subdirectories gracefully, and supports `Alt+S` / `Cancel` cooperative cancellation (`src/Folio.Scanning/FolderScannerService.cs`, `src/Folio.Security/PathGuard.cs`).
- **Managed Magic-Byte Signature & Non-Sensitive Metadata Inspection**
  - Reads at most 16 leading bytes from validated OS handles to identify JPEG, PNG, GIF, WebP, HEIC, AVIF, BMP, MP4, MOV, AVI, MKV, PDF, ZIP/OOXML, 7z, and RAR (`src/Folio.MediaInspect/MagicByteInspector.cs`).
  - Flags mismatched file extensions (`ExtensionMismatch = true`).
  - Extracts non-sensitive image dimensions, aspect ratio, camera model, exposure time, and screenshot heuristics (`MetadataExtractor`), recording only `HasGpsData` as a boolean and never storing GPS coordinates (`src/Folio.MediaInspect/ImageMetadataExtractor.cs`).
  - Extracts video durations in managed code and classifies `< 10.0s` (`QuickClips`), `10.0s–60.0s` (`BRoll`), `> 60.0s` (`LongTakes`), or unparseable/non-positive durations (`ReviewRequired`) (`src/Folio.MediaInspect/VideoMetadataExtractor.cs`).
- **Isolated Low-Integrity Thumbnailing & Tensor Preprocessing**
  - `Folio.MediaWorker.exe` lowers its own process token Mandatory Integrity Level to Low (`0x1000` via `LowIntegrityGuard.Apply()`), strips dangerous privileges, and runs inside a Win32 Job Object (`512 MB` memory limit, `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) managed by `WorkerProcessManager`.
  - Requests read-only duplicated handles from Medium-IL `Folio.App.exe` over `FolioHandleBroker_{AppPid}` (`HandleBrokerServer` + `PathGuard`), decodes images via native WIC (`20 MB` input cap, `25,000 px` max dimension, `250M` max pixels, `5s` decode timeout), strips all EXIF/GPS/ICC metadata, and streams `<= 100 KB` JPEG thumbnails or `224×224×3` float32 RGB tensors (`[-1.0, 1.0]`) back over `FolioMediaWorker_{ParentPid}` (`src/Folio.MediaWorker/ThumbnailGenerator.cs`, `src/Folio.MediaWorker/TensorExtractor.cs`).
- **Offline SigLIP Photo Classification & Integrity Gating**
  - Verifies `siglip-vision-encoder.onnx` and `category-prototypes.bin` in constant time (`CryptographicOperations.FixedTimeEquals`) against `models/manifest.json` (`src/Folio.Inference/ModelManifestLoader.cs`), failing closed when unconfigured (`REPLACE_WITH_*`) or tampered.
  - Fast-paths screenshots (`0.95` confidence) without tensor IPC or ONNX execution (`MediaClassificationOrchestrator.ClassifyAndPersistPhotoAsync`).
  - Scores remaining photos via `Microsoft.ML.OnnxRuntime.DirectML` (trying DirectML EP first, falling back to CPU EP) across 6 prototype vectors (`Screenshots`, `NightAndMood`, `GoldenHour`, `SkyAndSea`, `PortraitShots`, `EverydayPhotos`) with raw cosine threshold gating (`0.20` default in `models/manifest.json` -> `ReviewRequired` below threshold) (`src/Folio.Inference/SigLipClassifier.cs`).
- **Opt-In Model Acquisition & DPAPI Settings Protection**
  - Presents an explicit informed-consent dialog (`ModelAcquisitionDialog`) on startup when models are absent/unconfigured, with `Not Now`, `Never Ask Again`, and `Download & Enable` (`src/Folio.Inference/ModelDownloadService.cs`, `src/Folio.App/ViewModels/ModelAcquisitionViewModel.cs`).
  - Encrypts `settings.json` via Windows DPAPI (`DataProtectionScope.CurrentUser`) using atomic temp-write + replace (`src/Folio.Persistence/SettingsProtectionService.cs`).
- **Size-Filtered Exact SHA-256 Duplicate Detection (Zero Auto-Delete)**
  - Groups scanned files by exact `ByteSize`, skips hashing unique-size files, streams 64 KB chunked SHA-256 hashes (max 2 GB/file, parallelism 2) for size collisions, persists `DuplicateGroup` clusters, displays leaf filenames only (`DuplicateGroupsPanelControl`), and lets users optionally pick a `"Keep this"` primary copy without any delete action (`src/Folio.Organisation/DuplicateDetectionService.cs`).
- **Preview-First Transactional Organisation (`Copy` / `Move`) & Batch Undo**
  - Runs pre-flight validation (destination validity, system folder exclusion, destination-inside-source exclusion, `FILE_FLAG_DELETE_ON_CLOSE` writability probe, `1.1x` disk space warning, 10% source sample check, `_1.._999` collision naming, and plan-time source SHA-256 locking) and persists `JournalEntry` rows (`Status = Planned`) before showing `PreFlightReviewDialog` (`src/Folio.Organisation/OrganisationBatchPlanner.cs`).
  - Requires checking `"I have reviewed the destination and want to proceed."` to enable **Organise Now**, then copies via `FileMode.CreateNew` with post-copy SHA-256 verification (for `Move`, deletes source only after verified destination copy) (`src/Folio.Organisation/OrganisationBatchExecutor.cs`).
  - Supports reverse-order batch Undo from the `HISTORY` panel (`HistoryPanelControl`), verifying destination SHA-256 has not been modified (`UndoSkippedModified`) and never overwriting occupied source locations (`UndoSkippedConflict`) (`src/Folio.Organisation/UndoService.cs`).
- **Visual Light-Table Workspace, Curved-Path Flight Overlay & Redacted Logging**
  - Virtualized polaroid grid (`UniformGridLayout` inside `ItemsRepeater`) with deterministic `[-2.5°, +2.5°]` tilt (`PolaroidLayoutMath`), left-panel category filtering (`CategoryCardsPanelControl`), compositor cubic-Bezier flight animations capped at `N = 12` concurrent proxies with OS `UISettings.AnimationsEnabled` reduced-motion bypass (`FlightOverlayCanvas`), and daily JSON-line logs under `%LOCALAPPDATA%\FOLIO\logs\` scrubbed via `PathRedactor` (`src/Folio.Security/RedactedLogger.cs`, `FileRedactedLogWriter.cs`).

---

## 3. System Architecture & Tech Stack

### Tech Stack Table

| Layer | Technology / Package | Exact Version | Role in FOLIO |
| :--- | :--- | :--- | :--- |
| **Runtime & Language** | `.NET 10` / `C#` (`LangVersion=latest`, `Nullable=enable`, `TreatWarningsAsErrors=true`) | `10.0.102` SDK (`net10.0-windows10.0.19041.0`) | Desktop runtime, async channels, span/pooled I/O, deterministic builds (`Directory.Build.props`) |
| **Frontend (UI)** | `Microsoft.WindowsAppSDK` (`WinUI 3`) | `2.7.0` | Native Fluent desktop window, `ItemsRepeater`, `FolderPicker`, `ContentDialog`, `Compositor` animations |
| **Frontend Tooling & Graphics** | `Microsoft.Windows.SDK.BuildTools` | `10.0.26100.9457` | XAML compiler & Windows metadata tooling (`Directory.Packages.props`) |
| **Frontend Graphics** | `Microsoft.Graphics.Win2D` | `1.4.0` | Win2D graphics integration package referenced by `Folio.App` |
| **MVVM State** | `CommunityToolkit.Mvvm` | `8.4.2` | Source-generated `[ObservableProperty]` and `[RelayCommand]` ViewModels |
| **Win32 Interop** | `Microsoft.Windows.CsWin32` | `0.3.371` | Source-generated P/Invoke for `CreateFileW`, `GetFinalPathNameByHandleW`, `GetFileInformationByHandle`, `CreateJobObject`, `SetTokenInformation`, `DuplicateHandle`, WIC COM |
| **Database** | `Microsoft.Data.Sqlite` | `10.0.15` | Local `STRICT` SQLite persistence (`WAL`, `synchronous=FULL`, `foreign_keys=ON`) at `%LOCALAPPDATA%\FOLIO\index.db` |
| **Local Security / Protection** | `System.Security.Cryptography.ProtectedData` + Windows Low IL + NTFS ACLs | `8.0.0` | No login/auth layer (single-user desktop app); DPAPI `CurrentUser` encryption for `settings.json`, Low-IL worker (`0x1000`), `DuplicateHandle` root-confined file broker |
| **AI / ML Inference** | `Microsoft.ML.OnnxRuntime.DirectML` + `Microsoft.AI.DirectML` | `1.24.4` / `1.15.4` | Local `SigLIP Base` (`siglip-base-patch16-224`) ONNX inference with DirectML GPU + CPU EP fallback |
| **Metadata Parsing** | `MetadataExtractor` | `2.9.3` | Pure managed EXIF/image header & QuickTime/AVI duration extraction (`Folio.MediaInspect`) |
| **Logging & Analysis** | `Microsoft.Extensions.Logging.Abstractions` + `Microsoft.CodeAnalysis.BannedApiAnalyzers` | `10.0.15` / `5.6.0` | Redacted JSON-line log abstraction + compile-time ban on networking, `WebView2`, `Path.Combine`, `File.Move`, `File.Delete` (`BannedSymbols.txt`) |
| **Testing** | `Microsoft.NET.Test.Sdk` + `xunit` + `xunit.runner.visualstudio` | `18.12.0` / `2.9.3` / `3.1.5` | Unit, integration, and security/UIA audit suites |
| **Installer & Tooling** | `WixToolset.Sdk` (+ `UI.wixext`, `Util.wixext`) + Python (`tools/ComputePrototypes.py`) | `4.0.5` | Per-user MSI packaging (`Scope="perUser"`) and offline SigLIP prototype matrix generation |

### Architecture Diagram

```mermaid
flowchart LR
    UI["Folio.App.exe (WinUI 3, Medium IL)"]
    Scanner["Folio.Scanning & Folio.MediaInspect"]
    Org["Folio.Organisation (Planner, Executor, Undo)"]
    Inf["Folio.Inference (SigLipClassifier & ModelDownloadService)"]
    Broker["HandleBrokerServer (FolioHandleBroker_{AppPid})"]
    Worker["Folio.MediaWorker.exe (Low IL 0x1000 + 512MB Job Object)"]
    DB["SQLite WAL (%LOCALAPPDATA%/FOLIO/index.db)"]
    Settings["DPAPI settings.json & Redacted Logs"]
    FS["User Authorised Folders & Destination Tree"]
    HF["Hugging Face (Opt-In Consent Only)"]

    UI -->|"User picks root & starts scan"| Scanner
    Scanner -->|"16B magic bytes & metadata"| FS
    Scanner -->|"Upsert ScannedFile & Classification"| DB
    UI -->|"ThumbnailRequest / TensorRequest (Named Pipe)"| Worker
    Worker -->|"HandleTransferRequest (ReadOnly)"| Broker
    Broker -->|"PathGuard + CreateFileW + DuplicateHandle"| FS
    Worker -->|"Sanitized JPEG <=100KB / 224x224 Tensor"| UI
    Worker -->|"224x224x3 Float32 Tensor"| Inf
    Inf -->|"SHA-256 Verified ONNX & Prototypes"| DB
    HF -.->|"One-time ModelDownloadService"| Inf
    UI -->|"Approve Pre-Flight -> Copy/Move/Undo"| Org
    Org -->|"JournalEntry (Planned->Verified/RolledBack)"| DB
    Org -->|"CreateNew + SHA-256 Verify"| FS
    UI -->|"DPAPI Read/Write & PathRedactor"| Settings
```

### Repository Structure

```text
Folio/
├── Folio.sln                                   # Visual Studio / dotnet solution (9 src + 3 test projects)
├── Directory.Build.props                       # Shared net10.0-windows10.0.19041.0 settings, strict analyzers, lockfile enforcement
├── Directory.Packages.props                    # Central Package Management pinning all NuGet versions
├── BannedSymbols.txt                           # Banned APIs enforced via Roslyn BannedApiAnalyzers
├── README.md                                   # Project documentation (this file)
├── Architecture.md / PRD.md / Design.md / Rules.md / Task.md  # Design, governance, and sprint specs
├── models/
│   └── manifest.json                           # Model metadata, expected SHA-256 digests, download URLs, and 0.20 threshold
├── docs/
│   ├── MODEL_ACQUISITION.md                    # Guide for exporting SigLIP ONNX weights and computing prototypes
│   ├── PERFORMANCE.md                          # Benchmark harness metrics and hardware guidelines
│   └── DISTRIBUTION_CHECKLIST.md               # Pre-distribution release & signing readiness checklist
├── installer/
│   ├── Folio.Installer.wixproj                 # WiX v4 MSI project (x64)
│   ├── Folio.Installer.wxs                     # Per-user MSI definition preserving %LOCALAPPDATA%\FOLIO\
│   ├── build-installer.ps1                     # Self-contained publish + WiX v4 MSI build script
│   ├── CODESIGNING.md                          # EV code-signing commands (signtool.exe)
│   ├── License.rtf                             # EULA template (placeholder text before distribution)
│   └── README.md                               # Installer build & validation notes
├── tools/
│   ├── ComputePrototypes.py                    # Offline Python generator for 6x768 float32 category-prototypes.bin
│   └── Verify-Publish.ps1                      # Publish verification script (payloads & network DLL check)
├── src/
│   ├── Folio.Core/                             # Domain records, enums, IPC JSON framing, UI logic helpers
│   ├── Folio.Security/                         # PathGuard (Win32 handles), HandleBrokerServer, PathRedactor, RedactedLogger, Sha256StreamHasher
│   ├── Folio.Persistence/                      # AppDataPaths, SqliteConnectionFactory, DatabaseMigrator, SQL migrations, repositories, DPAPI UserSettingsStore
│   ├── Folio.Scanning/                         # FolderScannerService recursive enumerator, ScanOptions, ScanProgress
│   ├── Folio.MediaInspect/                     # MagicByteInspector, ImageMetadataExtractor, VideoMetadataExtractor, ScanOrchestrator, MediaClassificationOrchestrator
│   ├── Folio.MediaWorker/                      # Out-of-process Low-IL worker EXE hosting WIC ThumbnailGenerator & TensorExtractor
│   ├── Folio.Inference/                        # ModelManifestLoader, PrototypeLoader, SigLipClassifier (ONNX/DirectML), ModelDownloadService
│   ├── Folio.Organisation/                     # DuplicateDetectionService, OrganisationBatchPlanner, OrganisationBatchExecutor, UndoService
│   └── Folio.App/                              # WinUI 3 desktop shell (App.xaml.cs, MainWindow, Controls/, ViewModels/, Services/, Styles/)
└── tests/
    ├── Folio.UnitTests/                        # Pure unit tests for core math, media inspection, model loader, planner, executor, DPAPI, logging
    ├── Folio.IntegrationTests/                 # SQLite WAL, scanner junctions/ACLs, worker named-pipe IPC, end-to-end organisation/undo, benchmarks
    └── Folio.SecurityTests/                    # Live Low-IL worker & DuplicateHandle isolation tests, PathGuard, IL network audit, XAML UIA checks
```

---

## 4. Prerequisites

### Required for Building & Running from Source
- **Operating System:** Windows 10 (version 2004 / Build `19041` or newer) or Windows 11 (`x64` or `arm64`).
- **.NET SDK:** `.NET 10 SDK` (`10.0.102` or newer verified in workspace via `dotnet --info`).
- **Windows SDK / Build Tools:** Windows 10/11 SDK (`10.0.19041.0` minimum; `Microsoft.Windows.SDK.BuildTools` `10.0.26100.9457` restores via NuGet).
- **Hardware Baseline (`docs/PERFORMANCE.md`):** 64-bit `x64` CPU, 4 GB RAM minimum (8 GB+ recommended for `> 10,000`-item libraries and ONNX inference), SSD strongly recommended for large libraries.
- **External Accounts / API Keys:** **None required.** (Optional one-time public HTTPS model fetch from `huggingface.co/google/siglip-base-patch16-224` once checksums are configured.)

### Optional Tooling
- **AI Model Export & Prototype Generation (`docs/MODEL_ACQUISITION.md`):**
  - Python 3 with `torch` and `transformers` (to export `google/siglip-base-patch16-224` vision tower to ONNX opset 17+).
  - `onnxruntime`, `Pillow`, and `numpy` (to run `tools/ComputePrototypes.py`).
- **Installer Packaging (`installer/README.md`):**
  - WiX Toolset v4 CLI (`wix` `4.0.5`) with `WixToolset.UI.wixext/4.0.5` and `WixToolset.Util.wixext/4.0.5`.
- **Code Signing (`installer/CODESIGNING.md`):**
  - Windows SDK `signtool.exe` + an Extended Validation (EV) code signing certificate.

---

## 5. Installation & Local Setup

### 1. Clone and Restore Dependencies
`Directory.Build.props` enforces `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true` whenever `packages.lock.json` is present.

```powershell
git clone https://github.com/Daniishhhhh/Folio.git
cd Folio

# Restore all solution packages using existing packages.lock.json files
dotnet restore Folio.sln --locked-mode
```

### 2. Build the Solution
Because `Folio.App` targets `x64;ARM64` (not `AnyCPU`), specify `-p:Platform=x64` when building the solution or `Folio.App.csproj`. Building `Folio.App` automatically triggers the `CopyMediaWorkerExecutable` MSBuild target to copy `Folio.MediaWorker.exe` and `models\manifest.json` (plus weights if present) into the app output directory.

```powershell
# Debug build
dotnet build Folio.sln -p:Platform=x64 --no-restore

# Release build
dotnet build Folio.sln -c Release -p:Platform=x64 --no-restore
```

### 3. Database Initialization & Migrations
There is **no separate database CLI migration or seed command**. On first launch, `App.xaml.cs` invokes `DatabaseMigrator.InitializeAndMigrateAsync`, which creates `%LOCALAPPDATA%\FOLIO\index.db` and automatically applies embedded SQL scripts (`001_InitialSchema.sql`, `002_Sprint4JournalColumns.sql`).

### 4. Optional: Configure Local AI Photo Classification Weights
Out of the box, `models/manifest.json` ships with placeholder checksums (`REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT`) and no `.onnx` or `.bin` weights in Git. Without weights, FOLIO runs normally in fail-closed mode (`IsClassificationAvailable = false`) and routes non-screenshot photos to `Review Required`.

To enable local SigLIP classification (see [`docs/MODEL_ACQUISITION.md`](docs/MODEL_ACQUISITION.md)):

1. Export the vision encoder from [`google/siglip-base-patch16-224`](https://huggingface.co/google/siglip-base-patch16-224) to `models\siglip-vision-encoder.onnx` (opset `17`, input `"pixel_values"`, output `"image_embeds"`):
   ```powershell
   python -c "from transformers import SiglipVisionModel; import torch; m=SiglipVisionModel.from_pretrained('google/siglip-base-patch16-224').eval(); torch.onnx.export(m, torch.zeros(1,3,224,224), 'models/siglip-vision-encoder.onnx', input_names=['pixel_values'], output_names=['image_embeds'], opset_version=17, dynamic_axes={'pixel_values': {0: 'batch'}})"
   Get-FileHash .\models\siglip-vision-encoder.onnx -Algorithm SHA256
   ```
2. Prepare a reference folder containing the 6 exact subdirectories (`Screenshots`, `NightAndMood`, `GoldenHour`, `SkyAndSea`, `PortraitShots`, `EverydayPhotos`) and compute `models\category-prototypes.bin` (`18,432` bytes):
   ```powershell
   pip install onnxruntime Pillow numpy
   python tools\ComputePrototypes.py --images-dir path\to\reference_images
   ```
3. Update `models\manifest.json` with the lowercase 64-character SHA-256 digests and exact `expectedBytes` for both artifacts, then rebuild `Folio.App` so MSBuild copies the verified files into the output `models\` folder.

### OS-Specific Notes
- **Windows Only:** `Folio.App`, `Folio.Security`, `Folio.MediaWorker`, and `Folio.Organisation` depend on WinUI 3, WIC, DPAPI, and Win32 P/Invoke (`net10.0-windows10.0.19041.0`). Building or running natively on macOS/Linux is not supported.
- **NTFS Junctions vs. Symlinks in Tests:** Integration tests use NTFS directory junctions (`mklink /J`) so they run under standard user privileges without requiring Windows Developer Mode.

---

## 6. Environment Variables & Configuration

FOLIO **does not define or read any custom environment variables** (no `FOLIO_*` variables, no `.env` loader, and no `.env.example` file exists in the repository; `.gitignore` ignores `.env` / `.env.*` only as a generic precaution).

All configuration is derived from Windows user profile directories, embedded/local JSON manifests, DPAPI-protected user settings, and internal worker CLI flags:

| Configuration Item | Required | Default / Example | Purpose / Where Defined |
| :--- | :--- | :--- | :--- |
| `LOCALAPPDATA` (OS env var via `SpecialFolder.LocalApplicationData`) | Yes (OS-provided) | `C:\Users\<User>\AppData\Local\FOLIO\` | Root directory for `index.db`, `settings.json`, `models/`, `logs/`, `thumbnails/` (`src/Folio.Persistence/AppDataPaths.cs`) |
| `models/manifest.json` | Yes (bundled) | `confidenceThreshold: 0.20`, `modelVersion: "siglip-v1"` | Defines model filenames, `downloadUrl`, `expectedBytes`, `sha256` digests, `categoryOrder`, and raw cosine threshold (`src/Folio.Inference/ModelManifestLoader.cs`) |
| `%LOCALAPPDATA%\FOLIO\settings.json` | No (auto-created) | `{ "modelAcquisitionDeclinedPermanently": false, "lastModelAcquisitionPromptVersion": "siglip-v1" }` | Base64 DPAPI (`CurrentUser`) encrypted `UserSettings` persisted when user clicks `"Never Ask Again"` (`src/Folio.Persistence/UserSettingsStore.cs`) |
| `Folio.MediaWorker.exe --pipe-id <token>` | Yes (when launching worker directly) | `--pipe-id 12345` | Alphanumeric/`_`/`-` token (`<= 64` chars) naming pipe `FolioMediaWorker_<token>` (`src/Folio.MediaWorker/Program.cs`) |
| `Folio.MediaWorker.exe --broker-pipe <name>` | No | `--broker-pipe FolioHandleBroker_12345` | Enables `DuplicateHandle` brokered file reads from host `Folio.App.exe` |
| `Folio.MediaWorker.exe --disable-path-fallback` | No (flag) | `--disable-path-fallback` | Disables direct non-reparse path-open fallback in worker (used in strict handle-broker security tests) |

---

## 7. Running the Application

Because FOLIO is a desktop WinUI 3 application, there are **no HTTP ports, localhost URLs, Swagger/OpenAPI endpoints, or Docker workflows**.

### Development Mode
Run directly via `.NET CLI` or execute the compiled binary from the `x64` output directory:

```powershell
# Option 1: Build and launch via dotnet run (x64)
dotnet run --project src\Folio.App\Folio.App.csproj -p:Platform=x64

# Option 2: Launch compiled Debug executable directly
.\src\Folio.App\bin\x64\Debug\net10.0-windows10.0.19041.0\Folio.App.exe
```

### Self-Contained Release Publish
Produces an unpackaged self-contained `win-x64` bundle (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `PublishTrimmed=false`, `PublishSingleFile=false`) that runs without `.NET 10` or Windows App Runtime preinstalled:

```powershell
dotnet publish src\Folio.App\Folio.App.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  --no-restore `
  -p:Platform=x64

# Verify required executables and check against forbidden networking/WebView2 assemblies
.\tools\Verify-Publish.ps1 -PublishDir .\src\Folio.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\publish

# Run published desktop executable
.\src\Folio.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\publish\Folio.App.exe
```

### Runtime Endpoints & Window Dimensions
- **Desktop Window (`MainWindow.xaml.cs`):** Opens at `1280 × 800` px (minimum `1024 × 680` px) with custom title bar (`AppTitleBar`) and `Alt+S` scan shortcut.
- **Internal IPC Pipes (Current User Only):**
  - Worker RPC pipe: `\\.\pipe\FolioMediaWorker_{AppPid}`
  - Reverse Handle Broker pipe: `\\.\pipe\FolioHandleBroker_{AppPid}`

---

## 8. Core Interfaces, UI Routes & IPC Protocol

### A. Desktop UI Views, Controls & User Actions (`src/Folio.App/`)

| Surface / Control | Primary Controls & Bindings | Purpose & State Behavior |
| :--- | :--- | :--- |
| **`ToolbarControl.xaml`** | `Choose Folders` (`TabIndex=1`), `Demo` (`TabIndex=2`), `Replay` (`TabIndex=3`), `Scan`/`Cancel Scan` (`TabIndex=4`, `Alt+S`), `Organise` (`TabIndex=5`), `About` (`TabIndex=6`) | Drives root authorisation, sample demo toggle, scan lifecycle, organisation modal flow, and license/version info. `Organise` stays disabled until scan + classification + duplicate detection complete (`IsOrganiseEnabled`). |
| **`CategoryCardsPanelControl.xaml`** (Left Panel, `252px`) | 7 `CategoryCardControl` items (`Screenshots`, `Night & Moody`, `Golden Hour`, `Sky & Sea`, `Portrait Shots`, `Everyday Photos`, `Review Required`) + `× Clear` chip | Displays live counts, up to 3 preview thumbnails, and mean confidence bar (`184px` track). Clicking/pressing `Enter`/`Space` filters the centre grid in-memory (`ThumbnailGridFilterService`). |
| **`SplitContent.xaml` & `ThumbnailGridControl.xaml`** (Centre Panel, `1fr`) | `DEMO MODE ACTIVE` banner, `Scanning...` progress bar (`Cancel`), filter status row (`Clear Filter`), empty state CTA, virtualized `ItemsRepeater` (`UniformGridLayout` `192×228`) | Renders `176×212` polaroid `ThumbnailCardControl` cards with lazy worker thumbnails (`SemaphoreSlim(4)`), deterministic tilt, filename, size, and confidence chip (`Category · XX%`). |
| **`FilesSummaryPanelControl.xaml`** (Right Panel, `332px`) | `VIDEOS` (`Quick Clips`, `B-roll`, `Long Takes`), `DuplicateGroupsPanelControl`, `DOCUMENTS & OTHER`, `REVIEW REQUIRED`, `HistoryPanelControl` | Summarizes non-photo tallies, expandable SHA-256 duplicate clusters (`Keep this` radio selection, leaf filenames only), and past batches with `Undo` buttons. |
| **`ModelAcquisitionDialog.xaml`** | `Never Ask Again`, `Not Now`, `Download & Enable` / `Retry`, progress bar (`Verifying integrity…`) | Appears at startup when models are missing/unconfigured unless permanently declined in DPAPI `settings.json`. |
| **`PreFlightReviewDialog.xaml`** | Mode banner (`Copy` / `Move`), counts, destination path, `DESTINATION STRUCTURE` preview, error/warning banners, mandatory checkbox, `Cancel`, `Organise Now` | Blocks execution (`IsApproveEnabled = CanApprovePlan && HasUserConfirmedReview`) until user checks `"I have reviewed the destination and want to proceed."`. |
| **`AboutDialog.xaml`** | Dynamic `AppMetadata.FormatVersionHeading` (`FOLIO v1.0.0`), privacy summary, SigLIP Apache 2.0 attribution | Displays runtime version and attribution notices. |
| **`FlightOverlayCanvas.xaml`** | Hit-test-transparent `Canvas` (`ZIndex=100`) | Animates up to `N = 12` completed cards along a quadratic/cubic Bezier arc (`380 ms`, `20 ms` stagger) unless OS Reduced Motion is active. |

### B. Named Pipe IPC Protocol (`src/Folio.Core/IpcContracts.cs`)

All worker IPC runs over local Windows Named Pipes (`PipeOptions.CurrentUserOnly`) using **4-byte little-endian length-prefixed UTF-8 JSON** (`FolioIpcJsonContext`, camelCase, null fields omitted, `MaxMessageBytes = 8 MB`):

| Pipe & Direction | Request Payload | Response Payload | Purpose & Limits |
| :--- | :--- | :--- | :--- |
| **`FolioMediaWorker_{Pid}`**<br>`Folio.App` ➔ `Folio.MediaWorker` | `WorkerRequestEnvelope` with `ThumbnailRequest(requestId, canonicalPath, requestedSizePixels, detectedType)` | `WorkerResponseEnvelope` with `ThumbnailResponse(requestId, success, jpegBytes, errorMessage, generationDurationMs)` | Decodes `JPEG`/`PNG`/`GIF`/`BMP`/`WebP` (`<= 20 MB`), scales proportionally (`<= 240 px` default), strips all EXIF/GPS/XMP, returns JPEG `<= 100 KB`. `30s` IPC timeout; `5s` decode timeout. |
| **`FolioMediaWorker_{Pid}`**<br>`Folio.App` ➔ `Folio.MediaWorker` | `WorkerRequestEnvelope` with `ClassificationTensorRequest(requestId, canonicalPath, detectedType)` | `WorkerResponseEnvelope` with `ClassificationTensorResponse(requestId, success, float32Pixels, errorMessage, extractionDurationMs)` | Decodes and scales image to `224×224` RGB (`150,528` floats normalized `(px / 255f - 0.5f) / 0.5f` in `[-1.0, 1.0]`). |
| **`FolioHandleBroker_{Pid}`**<br>`Folio.MediaWorker` ➔ `Folio.App` | `HandleTransferRequest(requestId, canonicalPath, requestedAccess: ReadOnly)` | `HandleTransferResponse(requestId, success, handleValue, errorMessage)` | Host validates caller PID + `PathGuard` containment inside authorised roots, opens non-reparse read handle (`<= 20 MB`), and calls `DuplicateHandle` into worker PID. |

### C. Core Backend Service Interfaces (`src/Folio.*`)

- `IFolderScannerService` / `IScanOrchestrator` — Bounded channel (`100` items, `2` inspection workers, `250 ms` progress throttle) coordinating directory traversal, media inspection, and duplicate detection.
- `IMagicByteInspector` / `IImageMetadataExtractor` / `IVideoMetadataExtractor` — Pure managed inspection layer.
- `IPhotoClassifier` (`SigLipClassifier` / `RuntimePhotoClassifierProxy`) & `IModelDownloadService` (`ModelDownloadService`) — Offline SigLIP scoring and consent-gated model download.
- `IDuplicateDetectionService` — Size-filtered SHA-256 duplicate grouping.
- `IOrganisationBatchPlanner` / `IOrganisationBatchExecutor` / `IUndoService` — Pre-flight planning, `CreateNew` + SHA-256 execution, and hash-verified batch rollback.
- `IUserSettingsStore` — DPAPI-protected `settings.json` persistence.

---

## 9. Data Model & Storage

### Protected Local Storage Layout (`%LOCALAPPDATA%\FOLIO\`)
Managed by `AppDataPaths` (`src/Folio.Persistence/AppDataPaths.cs`):
- `index.db` (+ `-wal` / `-shm`): SQLite database opened with `PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;` (`SqliteConnectionFactory.cs`). On startup, `DatabaseMigrator` runs `PRAGMA quick_check;` and writes `index.db.v{N}.bak` before applying higher schema versions.
- `settings.json`: Base64 DPAPI (`CurrentUser`) encrypted JSON for `UserSettings`.
- `models\`: User-local copy of `manifest.json` and downloaded/copied model artifacts (`siglip-vision-encoder.onnx`, `category-prototypes.bin`).
- `logs\folio-YYYYMMDD.log`: Daily JSON-line log files at `Information` level and above (`FileRedactedLogWriter.cs`), scrubbed via `PathRedactor`.
- `thumbnails\`: Directory created by `AppDataPaths.EnsureDirectoriesCreated()`, currently unused because thumbnails stream in-memory from `Folio.MediaWorker.exe` (`OAD-4`).

### SQLite Schema (`001_InitialSchema.sql` + `002_Sprint4JournalColumns.sql`)

All tables are `STRICT` SQLite tables using 32-char hyphenless GUID `TEXT` primary keys:

1. **`SchemaVersion`** (`Version` PK, `AppliedAtUtc`, `Description`) — Tracks applied migrations (`1` = initial schema, `2` = Sprint 4 journal/duplicate columns).
2. **`RootFolder`** (`Id` PK, `CanonicalPath` UNIQUE, `DisplayName`, `IsEnabled`, `AddedAtUtc`) — User-authorised root directories.
3. **`ScanSession`** (`Id` PK, `RootFolderId` FK, `Status`, `DiscoveredCount`, `ProcessedCount`, `SkippedAccessCount`, `SkippedSymlinkCount`, `StartedAtUtc`, `CompletedAtUtc`) — Tracks `Running | Completed | Cancelled | Failed` scans.
4. **`DuplicateGroup`** (`Id` PK, `Sha256Hex`, `ByteSize`, `FileCount >= 2`, `PrimaryFileId`, `CreatedAtUtc`, `UserSelectedKeeper` v2) — Exact duplicate clusters (`UNIQUE(Sha256Hex, ByteSize)`).
5. **`ScannedFile`** (`Id` PK, `ScanSessionId` FK, `RootFolderId` FK, `CanonicalPath`, `RelativePath`, `FileName`, `Extension`, `DetectedMediaKind`, `SignatureFormat`, `ExtensionMismatch`, `ByteSize`, `CreatedUtc`, `ModifiedUtc`, `VolumeSerialNumber`, `FileIndex`, `Sha256Hex`, `DuplicateGroupId` FK, `DurationSeconds`, `ThumbnailKey`, `ExifSummaryJson`, `ScanStatus`, `ErrorCode`, `DiscoveredAtUtc`) — Indexed files (`UNIQUE(RootFolderId, CanonicalPath)`).
6. **`ClassificationResult`** (`Id` PK, `ScannedFileId` UNIQUE FK, `ModelId`, `ModelVersion`, `ModelSha256`, `PredictedCategory`, `ConfidenceScore`, `IsLowConfidence`, `ConfidenceThreshold`, `ExplanationSummary`, `TopCandidatesJson`, `SignalBreakdownJson`, `UserOverrideCategory`, `ClassifiedAtUtc`) — Stores prediction, confidence, explanation, and optional override.
7. **`OrganisationBatch`** (`Id` PK, `Mode` `Copy|Move`, `DestinationRootCanonicalPath`, `Status`, `PlannedFileCount`, `CompletedFileCount`, `FailedFileCount`, `TotalPlannedBytes`, `CreatedAtUtc`, `ApprovedAtUtc`, `CompletedAtUtc`, `UndoneAtUtc`) — Transactional batch header.
8. **`JournalEntry`** (`Id` PK, `BatchId` FK, `ScannedFileId` FK, `OperationType`, `SourceCanonicalPath`, `SourceVolumeSerialNumber`, `SourceFileIndex`, `SourceSha256Hex`, `SourceByteSize`, `PlannedDestCanonicalPath`, `ActualDestCanonicalPath`, `CollisionRenamed`, `Status`, `ErrorCode`, `UpdatedAtUtc`, `UndoStatus` v2, `ExecutedAtUtc` v2, `VerifiedAtUtc` v2) — Per-file execution and rollback audit log.

### Organisation & Journal State Machine

```text
OrganisationBatch:
  Draft ──(PlanAsync passes)──► PreFlightValidated ──(ExecuteAsync / Approval)──► Approved ──► Executing
    └──(PlanAsync hard error)──► Failed                                                           │
                                                                         ┌────────────────────────┼───────────────────────┐
                                                                         ▼                        ▼                       ▼
                                                                     Completed              PartialFailure             Failed
                                                                         │                        │
                                                                         └───────────┬────────────┘
                                                                                     ▼ (UndoAsync)
                                                                                UndoPlanned ──► Undoing ──► Undone / UndoFailed

JournalEntry:
  Planned ──► InProgress ──► Verified ──(UndoAsync)──► RolledBack (UndoStatus: Undone)
                  │             │
                  ▼             ├──(Modified dest)──► Verified (UndoStatus: UndoSkippedModified)
                Failed          ├──(Source occupied)► Verified (UndoStatus: UndoSkippedConflict)
                                └──(Undo I/O error)─► UndoFailed
```

**Destination Folder Layout (`OrganisationBatchPlanner.cs`):** Under `<DestinationRoot>\Folio_Organised\`:
- **Photos:** `Photos/Screenshots`, `Photos/Night_and_Moody`, `Photos/Golden_Hour`, `Photos/Sky_and_Sea`, `Photos/Portraits`, `Photos/Everyday`, `Photos/Review_Required`
- **Videos:** `Videos/Quick_Clips`, `Videos/B_Roll`, `Videos/Long_Takes`, `Videos/Review_Required`
- **Other (when enabled in `OrganisationOptions`):** `Documents/`, `Other/`, and `Duplicates/Exact_Duplicates/` (for non-keeper copies only when `UserSelectedKeeper == 1`).

---

## 10. Testing & Verification Guide

### Automated Tests

The solution contains three xUnit test projects totaling **104 test cases** (`57` Unit, `28` Integration, `19` Security):

| Project | Test Count | Focus |
| :--- | :--- | :--- |
| `tests/Folio.UnitTests` | `57` | Core logic (`AppMetadata`, `PolaroidLayoutMath`, `CategoryCardLogic`, `DuplicateGroupLogic`, `FlightAnimationLogic`, `MediaGridFilterLogic`), `MagicByteInspector`, `ImageMetadataExtractor`, `VideoMetadataExtractor`, `ModelManifestLoader`, `ModelDownloadService`, `SigLipClassifier`, `OrganisationBatchPlanner`, `OrganisationBatchExecutor`, `UndoService`, `SettingsProtectionService`, `RedactedLogger` |
| `tests/Folio.IntegrationTests` | `28` (`23` default + `4` skipped `Performance` + `1` `RequiresModel`) | SQLite WAL durability, `FolderScannerService` junctions/ACLs/cancellation, `NamedPipeWorkerChannel`/`Server`, `TensorExtractor`, `ScanOrchestrator`, `DuplicateDetectionService`, `OrganisationBatchPlanner`/`Executor`/`UndoService`, WiX XML/PowerShell validation |
| `tests/Folio.SecurityTests` | `19` | Live `Folio.MediaWorker.exe` Low-IL (`0x1000`) & `HandleBrokerServer` `DuplicateHandle` isolation, `PathGuard`, `BannedSymbols`/IL network audit, `File.Delete`/`File.Move` audit, XAML UIA/FontSize>=11/TabIndex accessibility audit |

**Run the standard suite (Release configuration, excluding `Performance` & `RequiresModel`):**

```powershell
# Restore & build first so Folio.App.dll and Folio.MediaWorker.exe exist for IL/worker tests
dotnet restore Folio.sln --locked-mode
dotnet build Folio.sln -c Release -p:Platform=x64 --no-restore

# Run unit, integration, and security tests (run in a normal unsandboxed Windows session)
dotnet test tests\Folio.UnitTests\Folio.UnitTests.csproj -c Release --no-build
dotnet test tests\Folio.IntegrationTests\Folio.IntegrationTests.csproj -c Release --no-build --filter "Category!=Performance&Category!=RequiresModel"
dotnet test tests\Folio.SecurityTests\Folio.SecurityTests.csproj -c Release --no-build
```

**Optional Trait Suites:**
- **Model-Gated Inference Test (`Category=RequiresModel`):**
  ```powershell
  dotnet test tests\Folio.IntegrationTests\Folio.IntegrationTests.csproj -c Release --no-build --filter "Category=RequiresModel"
  ```
  *(Returns early without failing if `models/manifest.json` still contains `REPLACE_WITH_*` placeholders or weight files are absent.)*
- **Performance Benchmarks (`Category=Performance`):**
  All 4 methods in [`tests/Folio.IntegrationTests/PerformanceBenchmarks.cs`](tests/Folio.IntegrationTests/PerformanceBenchmarks.cs) currently carry `[Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]`, so `dotnet test --filter Category=Performance` will report them as skipped unless you temporarily remove the `Skip` attribute locally.

> **Verification Scope Note:** In the restricted sandbox environment used to audit this repository, `Folio.UnitTests` passed `57/57` (`-c Release --no-build`), while sandbox isolation blocked Windows Named Pipe connections (`UnauthorizedAccessException` in `WorkerIpcIntegrationTests`, `TensorIpcAndInferenceTests`, `MediaWorkerIntegrityTests`) and altered junction/ACL behavior (`FolderScannerIntegrationTests`: `16` passed, `7` failed in sandbox). Run `Folio.IntegrationTests` and `Folio.SecurityTests` in a standard unsandboxed Windows desktop session. Also note there are **no automated WinUI 3 GUI/E2E tests** launching `Folio.App.exe`.

---

### Smoke Test Checklist (5 Quick Checks)

1. **Zero-Warning Build:** Run `dotnet build Folio.sln -c Release -p:Platform=x64 --no-restore` and confirm `0 Warning(s)` and `0 Error(s)`.
2. **Publish Integrity Check:** Publish `win-x64` Release and run `.\tools\Verify-Publish.ps1`; verify `Folio.App.exe`, `Folio.MediaWorker.exe`, `models\manifest.json`, `onnxruntime.dll`, and `DirectML.dll` exist in the publish directory.
3. **Standard-User Launch (No UAC):** Launch `Folio.App.exe` and verify no UAC prompt appears, window opens at `1280×800`, and `Folio.MediaWorker.exe` spawns as a child process (can be verified in Task Manager / Process Explorer as Low Integrity).
4. **Local Persistence Creation:** Confirm `%LOCALAPPDATA%\FOLIO\index.db`, `index.db-wal`, and `%LOCALAPPDATA%\FOLIO\logs\folio-YYYYMMDD.log` are created cleanly without unhandled errors.
5. **Offline Model Fail-Closed Check:** With default placeholder `models/manifest.json`, dismiss `ModelAcquisitionDialog` via **Not Now** and verify the left panel displays `"Photo AI unavailable — model files missing or corrupted"` without crashing.

---

### End-to-End Manual QA Flows (Happy Paths)

#### Flow 1: First-Launch Model Consent & Persistence
1. Delete `%LOCALAPPDATA%\FOLIO\settings.json` (if present) and ensure `models\` does not contain verified weights.
2. Launch `Folio.App.exe`.
3. **Expected:** `ModelAcquisitionDialog` (`"Enable Photo Classification?"`) opens over the workspace.
   - Clicking **Not Now** closes the dialog for the current session; relaunching shows it again.
   - Clicking **Never Ask Again** writes DPAPI-encrypted ciphertext to `%LOCALAPPDATA%\FOLIO\settings.json` (inspect file with Notepad: must be Base64 ciphertext, not plaintext JSON). Relaunching does **not** show the dialog.
   - *(If `models/manifest.json` has valid Hugging Face URLs and real SHA-256 digests)* Clicking **Download & Enable** shows progress MB and `"Verifying integrity…"`, saves verified weights to `%LOCALAPPDATA%\FOLIO\models\`, and removes the `"Photo AI unavailable"` banner.

#### Flow 2: Folder Selection, Scan (`Alt+S`), Thumbnail Streaming & Filtering
1. Prepare a test folder `C:\Temp\FolioQA_Mixed` containing: 3 `.jpg`/`.png` photos, 1 `1920×1080` PNG screenshot, 1 short `.mp4` (`<10s`), 1 medium `.mp4` (`15–45s`), 1 `.pdf`, and 2 identical copies of a photo (`copyA.jpg`, `copyB.jpg` in a subfolder).
2. Click **Choose Folders** and select `C:\Temp\FolioQA_Mixed`.
3. Click **Scan** (or press `Alt+S`).
4. **Expected:**
   - Inline progress bar displays `"Scanning..."`, real discovered/inspected counts, and transitions to `"Detecting duplicates…"` before completion.
   - Polaroid cards appear in the centre grid with sanitized WIC thumbnails (`<= 240px`), deterministic slight tilts, filenames, and sizes.
   - The `1920×1080` PNG routes to **Screenshots** (`95%` confidence chip) even without ONNX weights.
   - Clicking a left-panel category card (e.g., **Screenshots** or **Review Required**) highlights the card (`2px` `#1D4ED8` border), shows `"Showing X of Y files in <Category>"`, and filters the centre grid; clicking **× Clear** or **Clear Filter** restores all items.
   - Right panel updates `VIDEOS`, `EXACT DUPLICATES` (`1` group, `2 copies`), `DOCUMENTS & OTHER`, and `REVIEW REQUIRED`.
   - Toolbar **Organise** button transitions from disabled to enabled.

#### Flow 3: Duplicate Cluster Inspection & Keeper Selection
1. In the right panel under `EXACT DUPLICATES`, click the chevron (`▸`) on a duplicate group.
2. **Expected:** Group expands showing leaf filenames only (no full directory paths), file sizes, small thumbnails (if loaded), and `Keep this` radio buttons—initially **none** selected, and **zero** delete buttons anywhere.
3. Click `Keep this` on `copyA.jpg`.
4. **Expected:** `DuplicateGroup` persists `UserSelectedKeeper = 1` and `PrimaryFileId` in SQLite; UI displays `"copyA.jpg will be kept. Others will be moved/copied to Duplicates/Exact_Duplicates/ during organisation."`.

#### Flow 4: Pre-Flight Review, Copy/Move Execution & Curved Flight Animation
1. Click **Organise** in the toolbar.
2. Pick an empty destination folder outside `C:\Temp\FolioQA_Mixed` (e.g., `C:\Temp\FolioQA_Dest`).
3. In `"Choose Organisation Mode"`, click **Copy files** (or **Move files**).
4. **Expected:** `PreFlightReviewDialog` opens showing mode banner, exact counts (`Photos`, `Videos`, `Duplicates`, `Review Required`), `Total size`, `Destination`, and `DESTINATION STRUCTURE` (`...\Folio_Organised\`).
   - Verify **Organise Now** is **disabled** initially.
5. Check `"I have reviewed the destination and want to proceed."`, then click **Organise Now**.
6. **Expected:**
   - **Organise Now** executes the batch; status bar updates to `"Copy complete: N files verified, 0 failed."` (or Move).
   - For Move batches, up to `N = 12` completed photo thumbnails animate along a curved Bezier arc (`FlightOverlayCanvas`) toward their category cards before leaving the grid (or disappear immediately if Windows *Animation effects* are turned off).
   - Verify on disk under `C:\Temp\FolioQA_Dest\Folio_Organised\`: files exist under `Photos\...`, `Videos\...`, and `Duplicates\Exact_Duplicates\` (for non-keeper copy), with matching SHA-256 hashes. In Copy mode, originals in `C:\Temp\FolioQA_Mixed` remain intact; in Move mode, organised sources are removed only after destination hash verification.

#### Flow 5: Batch Undo & History Reconciliation
1. After Flow 4 completes, inspect the **HISTORY** section at the bottom of the right panel.
2. **Expected:** Batch row displays `<Mode> · <N> files · <Date>`, `Done` badge, and an **Undo** button.
3. Click **Undo**.
4. **Expected:** Confirmation dialog prompts `"Remove N files that FOLIO copied..."` (Copy) or `"Restore N moved files back to their original locations?"` (Move).
5. Confirm Undo.
6. **Expected:**
   - Copy-Undo removes only unedited FOLIO-created destination copies; Move-Undo copies files back to original source paths with SHA-256 verification before removing destination copies.
   - History badge updates to `Undone` and the **Undo** button disappears.

---

### Edge Cases & Error Handling to Verify

| Scenario | How to Reproduce / Test | Expected Code Behavior |
| :--- | :--- | :--- |
| **NTFS Junction / Symlink Escape** | Create a junction inside scan root (`mklink /J C:\Temp\FolioQA_Mixed\EscapeLink C:\Windows`) and scan | `PathGuard` / `FolderScannerService` skips reparse point (`SkippedSymlinkCount++`), logs redacted warning, never scans target (`SEC-01`) |
| **Access-Denied Subfolder** | Deny read permission (`icacls <subDir> /deny <User>:(OI)(CI)R`) on a subfolder and scan | Increments `SkippedAccessCount`, logs redacted warning, completes scanning sibling folders |
| **Extension Spoofing** | Rename a `.pdf` or `.exe` to `malicious.jpg` inside scan root | `MagicByteInspector` detects `PDF` or `Unknown`, sets `ExtensionMismatch = true`, routes to `Documents` or `Miscellaneous`—never passes bytes to WIC (`SEC-06`) |
| **Corrupt / Dimension-Bomb / Oversized Images** | Place a `> 20 MB` JPEG, `0`-byte `.jpg`, or corrupted JPEG header in scan root | `WicWorkerHelper` rejects `> 20 MB` / `> 25,000 px` / `> 250M px` / `> 32` IFD depth / `5s` timeout inside Low-IL worker; card displays `"Preview unavailable"` and photo routes to `ReviewRequired` (`SEC-02`, `SEC-08`) |
| **Video Duration Boundaries** | Test MP4/MOV/AVI fixtures at `0s` (or corrupt header), `9.9s`, `10.0s`, `60.0s`, `60.1s` | `VideoMetadataExtractor.ClassifyDuration` maps `<= 0 / null` -> `ReviewRequired`, `< 10.0s` -> `QuickClips`, `10.0–60.0s` -> `BRoll`, `> 60.0s` -> `LongTakes` |
| **Model Tampering** | Flip 1 byte in verified `.onnx` or `.bin` (or corrupt `manifest.json`) and launch | `ModelManifestLoader` throws `ModelIntegrityException` (`FixedTimeEquals` fail-closed), `InferenceSession` is not created, banner shows unavailable, non-screenshot photos route to `ReviewRequired` (`SEC-07`) |
| **Destination Hazards** | Pick destination inside scanned source root, inside `C:\Windows`, or read-only folder | `OrganisationBatchPlanner` sets `BatchStatus.Failed` with `DestinationInsideSource`, `DestinationInsideSystemDirectory`, or `DestinationNotWritable`; `Organise Now` stays disabled (`CanApprovePlan = false`) |
| **Filename Collisions (`_1.._999` & Limit)** | Scan two subfolders each containing `IMG_001.jpg` mapped to same category, or pre-populate `IMG_001.jpg`..`IMG_001_999.jpg` at destination | `TryAllocateNonCollidingPath` assigns `IMG_001_1.jpg` without overwrite; at 1,000th collision increments `ConflictUnresolvableCount` and shows warning in `PreFlightReviewDialog` (`DATA-03`) |
| **Mid-Batch Cancel / Disk Disconnect & Recovery** | Cancel execution mid-batch or disconnect destination drive | `OrganisationBatchExecutor` marks batch `PartialFailure`, completed entries `Verified`, failed entry `Failed` with error code, remaining entries untouched as `Planned` (`DATA-02`) |
| **Undo Conflict & Modified Copy Guard** | Edit a copied/moved file at destination (or place a new file at original Move source path) before clicking **Undo** | `UndoService` compares SHA-256 and checks `File.Exists(SourceCanonicalPath)`; skips modified file (`UndoSkippedModified`) or occupied source (`UndoSkippedConflict`) without overwriting (`DATA-05`) |
| **Log Privacy & EXIF GPS Stripping** | Inspect `%LOCALAPPDATA%\FOLIO\logs\*.log` and `ScannedFile.ExifSummaryJson` after scanning GPS-tagged JPEGs in nested folders | Zero personal folder paths, usernames, or GPS coordinates appear in logs (`[REDACTED_PATH]` only) or SQLite (`HasGpsData` boolean only) (`PRIV-01`..`PRIV-03`) |

---

## 11. Troubleshooting & Common Pitfalls

| Issue / Symptom | Root Cause | Exact Fix |
| :--- | :--- | :--- |
| **`dotnet build Folio.sln` fails with platform mismatch on `Folio.App`** | `Folio.App.csproj` declares `<Platforms>x64;ARM64</Platforms>` (WinUI 3 cannot build `AnyCPU`). | Pass `-p:Platform=x64` (or `-p:Platform=ARM64`): `dotnet build Folio.sln -p:Platform=x64` |
| **NuGet restore fails with `NU1004` (`RestoreLockedMode=true`)** | `Directory.Build.props` enforces locked mode when `packages.lock.json` exists. | Do not edit package versions without updating lockfiles via `dotnet restore Folio.sln --force-evaluate`. For clean CI/dev restores use `dotnet restore Folio.sln --locked-mode`. |
| **Startup shows `"Photo AI unavailable — model files missing or corrupted"`** | `models/manifest.json` still contains `REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT` or weights are absent. | Expected fail-closed behavior. Follow [`docs/MODEL_ACQUISITION.md`](docs/MODEL_ACQUISITION.md) to export weights, run `tools/ComputePrototypes.py`, and update `models/manifest.json` SHA-256 digests. |
| **All thumbnails show `"Preview unavailable"`** | `Folio.MediaWorker.exe` missing next to `Folio.App.exe`, image `> 20 MB`, `HEIC`/`AVIF` input, or worker blocked by security policy. | Rebuild `Folio.App` (`CopyMediaWorkerExecutable` copies worker files), check image size/format (`Jpeg/Png/Gif/Bmp/WebP` supported in `WicWorkerHelper`), and check `%LOCALAPPDATA%\FOLIO\logs\`. |
| **`NamedPipeClientStream` throws `UnauthorizedAccessException` in tests** | Running `Folio.IntegrationTests` or `Folio.SecurityTests` inside a restricted AppContainer/sandbox environment. | Run integration and security tests in a normal Windows Medium-IL terminal/desktop session. |
| **Pre-flight blocks with `"Destination folder cannot be inside any scanned source folder"`** | Chosen destination equals or is a subdirectory of an enabled `RootFolder`. | Choose a destination directory outside all scanned source trees (e.g., `D:\Organised_Media` instead of `D:\Photos\Organised`). |
| **`build-installer.ps1` fails on `wix` not found** | WiX v4 CLI and extensions are not installed globally. | Run: `dotnet tool install --global wix --version 4.0.5`, `wix extension add WixToolset.UI.wixext/4.0.5`, `wix extension add WixToolset.Util.wixext/4.0.5`. |
| **SmartScreen shows `"Unknown publisher"` on MSI/EXE** | Release binaries are unsigned until owner runs `signtool.exe`. | Follow [`installer/CODESIGNING.md`](installer/CODESIGNING.md) with an EV code signing certificate. |

---

## 12. Deployment & Known Limitations

### Deployment (Per-User WiX v4 MSI)
FOLIO v1.0 ships via a direct per-user WiX v4 MSI installer (`installer/Folio.Installer.wxs`, `Scope="perUser"`, zero UAC elevation, permanent `UpgradeCode: B8E4C7D2-9A51-4F3B-8C2E-7D6A1F9043E2`):

```powershell
# 1. Install WiX v4 prerequisites (once per release machine)
dotnet tool install --global wix --version 4.0.5
wix extension add WixToolset.UI.wixext/4.0.5
wix extension add WixToolset.Util.wixext/4.0.5

# 2. Publish self-contained win-x64 app and build installer\out\FOLIO-1.0.0-x64.msi
.\installer\build-installer.ps1

# 3. Validate MSI against ICE checks
wix msi validate .\installer\out\FOLIO-1.0.0-x64.msi
```

- **Install Target:** `%LOCALAPPDATA%\Programs\FOLIO\` (Start Menu shortcut created; optional Desktop shortcut via `-InstallDesktopShortcutByDefault` or `msiexec /i FOLIO-1.0.0-x64.msi INSTALLDESKTOPSHORTCUT=1`).
- **Uninstall Safety:** Uninstalling removes only `%LOCALAPPDATA%\Programs\FOLIO\` and preserves `%LOCALAPPDATA%\FOLIO\` (`index.db`, `settings.json`, `models/`, `logs/`).
- **Pre-Release Checklist:** See [`docs/DISTRIBUTION_CHECKLIST.md`](docs/DISTRIBUTION_CHECKLIST.md) and [`installer/CODESIGNING.md`](installer/CODESIGNING.md) before distributing publicly. Microsoft Store **MSIX** packaging is deferred to v2.

### Known Limitations & Gaps

The following gaps were verified directly against the current codebase:

1. **No Bundled AI Model Weights in Repository:** `models/manifest.json` contains `REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT` placeholders and no `.onnx` / `.bin` files. Until weights are exported/configured locally, `SigLipClassifier` stays disabled (`IsClassificationAvailable = false`), `ModelDownloadService` rejects placeholder checksums, and non-screenshot photos route to `ReviewRequired`.
2. **Video Duration UI Label Mismatch:** `FilesSummaryPanelControl.xaml` displays labels `Quick Clips (< 15s)`, `B-roll (15s – 3m)`, and `Long Takes (> 3m)`, whereas `VideoMetadataExtractor.ClassifyDuration` actually classifies durations at `< 10.0s`, `10.0s–60.0s`, and `> 60.0s`.
3. **Unwired UI Controls for Implemented Backend Capabilities:**
   - `ClassificationResult.UserOverrideCategory`, `ExplanationSummary`, `TopCandidatesJson`, and `SignalBreakdownJson` are persisted by `ClassificationResultRepository` and honored by `OrganisationBatchPlanner`, **but** `Folio.App` currently provides no UI control to inspect AI explanations or manually reassign a thumbnail's category.
   - `OrganisationOptions` supports `IncludeDocuments`, `IncludeOther`, and `PreserveOriginalStructure`, **but** `MainViewModel.OrganiseAsync` hardcodes all three to `false` with no UI toggles.
   - `App.xaml.cs` hardcodes `preferDirectMl: true` (no UI toggle in `UserSettings` to force CPU-only ONNX execution).
4. **500-Item Grid Reload Cap:** `MainViewModel.RefreshFromDatabaseAsync` loads `GetRecentAsync(500, ...)` from SQLite on app launch or post-Undo refresh, capping displayed polaroid thumbnails from persisted DB state at 500 items even when `index.db` contains more (summary counters still reflect full DB totals).
5. **Demo & Replay Stub Behavior:** Clicking **Demo** populates 5 synthetic filename/size placeholder cards without images or category badges, and **Replay** only updates `DemoReplayStatus` text (`"animations deferred to Sprint 3"`).
6. **All Moves Use Copy-Verify-Delete:** `OrganisationBatchExecutor` executes every `Move` operation (including same-volume moves) as `FileMode.CreateNew` copy + SHA-256 verification + source `File.Delete` (zero `MoveFileExW` renames), which temporarily requires free disk space even on same-volume moves.
7. **Limited Image Codec Coverage in `Folio.MediaWorker` & Video Parser Coverage:** `MagicByteInspector` detects `HEIC` and `AVIF`, but `WicWorkerHelper.IsSupportedImageType` only permits `Jpeg`, `Png`, `Gif`, `Bmp`, and `WebP` (so `HEIC`/`AVIF` fail thumbnail/tensor extraction and route to `ReviewRequired`). Camera RAW formats (`DNG`, `CR2`, `NEF`, `ARW`) map to `Unknown`/`Miscellaneous`, and `VideoMetadataExtractor` relies on `MetadataExtractor` (QuickTime/MP4/MOV and AVI directories; MKV/WebM durations are not parsed by `VideoMetadataExtractor`).
8. **Testing & CI Gaps:**
   - No `.github/workflows` CI configuration exists in the repository.
   - No automated WinUI 3 GUI/E2E test runner exercises `Folio.App.exe` interactively (`AccessibilityAuditTests` inspects XAML statically).
   - `PerformanceBenchmarks` tests carry `[Fact(Skip = "...")]`, so `--filter Category=Performance` skips them until `Skip` is removed locally.
9. **Pre-Release Legal & Publisher Placeholders:** `installer/Folio.Installer.wxs` (`[LEGAL ENTITY TODO BEFORE DISTRIBUTION]`), `installer/License.rtf` (`[LICENSE TEXT TO BE PROVIDED BEFORE DISTRIBUTION]`), and `AboutDialog.xaml` (`[LICENSE TEXT PLACEHOLDER — replace before distribution]`) must be updated before release.
10. **Repository Hygiene Items:** `masterplan.md` at the repository root is currently `0` bytes; `.gitignore` does not ignore `bin/` and `obj/` (build artifacts under `obj/` are tracked in Git); `Folio.MediaWorker` still uses a `CreateRestrictedToken` deferral (applies `LowIntegrityGuard` + privilege removal + `DuplicateHandle` brokered reads, falling back to non-reparse path open unless `--disable-path-fallback` is passed); SQLite page-level encryption (`SQLite3MC`) and disk thumbnail caching (`OAD-4`) remain deferred to v2.
