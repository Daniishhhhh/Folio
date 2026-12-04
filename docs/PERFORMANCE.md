# FOLIO Performance Characteristics & Benchmarks

## Benchmark Disclaimer

> Benchmarks run in automated test environment. Results are process-relative, not wall-clock accurate. Real-world performance will vary.

- **Test Host Environment:** Windows 11 (`OSVersion 10.0.26300`, `.NET 10.0.102`, `Release` build configuration, NVMe storage temp directory).

---

## Automated Benchmark Suite Results (`Task 5.5A`)

Measured by executing the 4 `[Trait("Category", "Performance")]` harnesses in [`PerformanceBenchmarks.cs`](../tests/Folio.IntegrationTests/PerformanceBenchmarks.cs):

| Benchmark | Workload | Soft Target | Measured Result | Notes |
|---|---|---|---|---|
| **1 — Scanner Throughput** | Recursive traverse & SQLite batch upsert of 1,000 synthetic files across nested directories (`FolderScannerService`) | `< 10 s`, `< 50 MB` managed delta | **306.4 ms**, **5.14 MB** delta | Pass (`1000` files discovered) |
| **2 — Thumbnail Pipeline** | 100 sequential `ThumbnailRequest` JPEGs (`100×100`) sent over `NamedPipeWorkerChannel` to live Low-IL `Folio.MediaWorker.exe` | `< 30 s` (`<= 300 ms/thumb`) | **409.8 ms** (**4.10 ms/thumb**) | Pass (`100` sanitized JPEGs decoded/encoded) |
| **3 — Duplicate Detection** | 500 files (`100` unique byte sizes + `100` groups × `4` copies) streamed SHA-256 (`DuplicateDetectionService`) | `< 60 s`, `100` groups | **633.8 ms** (`100` groups) | Pass (unique files skipped hashing) |
| **4 — Organisation Executor** | Pre-flight SHA-256 plan + transactional `CREATE_NEW` Copy + post-copy SHA-256 verification on 100 synthetic BMP files | `< 30 s` | **553.2 ms** (`100` verified) | Pass (`0` errors) |

In automated CI/test runs, these four methods carry `[Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]` per Task 5.5A and are excluded from default runs via `--filter "Category!=Performance&Category!=RequiresModel"`.

---

## Known Performance Characteristics

- **WIC Thumbnail Decoding (`Folio.MediaWorker`):** Decoding high-resolution camera JPEGs/HEICs in the Low-IL worker (plus cross-process `DuplicateHandle` + JPEG re-encode) is the primary UI-visible bottleneck for multi-thousand photo libraries. Concurrent decoding is throttled by `SemaphoreSlim(4)` in `Folio.App` and capped at `20 MB` input size per image (`5s` per-item decode timeout).
- **SHA-256 Duplicate Hashing & Copy Verification:** Streaming SHA-256 hashing across large duplicate groups and post-copy destination verification in `OrganisationBatchExecutor` is strictly I/O-bound (`MaxDegreeOfParallelism = 2`, 64 KB pooled buffers). Internal SSD/NVMe throughput substantially outperforms external USB/spinning HDD drives.
- **Local ONNX Photo Classification:** When `siglip-vision-encoder.onnx` is configured, DirectML GPU acceleration (when available) or bounded multi-thread CPU execution adds approximately **50–150 ms per photo** for `224×224` inference, sequentially scheduled after thumbnail population (`deferNonScreenshotPhotoAi`).

---

## Recommended Minimum Hardware

- **Operating System:** Windows 10 (1809 / Build 17763+) or Windows 11, **64-bit (`x64`)**.
- **Memory:** **4 GB RAM minimum**; **8 GB RAM or more recommended** for large (`> 10,000` item) media libraries and smooth ONNX inference alongside WinUI 3 virtualization.
- **Storage:** **SSD strongly recommended** for libraries exceeding **10,000 files** (accelerates both SQLite WAL journaling and SHA-256 duplicate/batch verification).
