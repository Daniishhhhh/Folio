# FOLIO Model Acquisition & Setup Guide

This guide explains how to acquire, export, verify, and configure the local **SigLIP** vision encoder and category prototype vectors used by **FOLIO** for offline photo classification.

FOLIO executes 100% locally on CPU (with optional DirectML GPU acceleration) and never ships proprietary or third-party neural network weights directly inside source control.

---

## Section 1 — What FOLIO Needs

To enable local AI photo classification, two verified files are required inside FOLIO's `models/` directory (`<repo>/models/` during development, or `<install-dir>\models\` / `%LOCALAPPDATA%\FOLIO\models\` for installed runs):

### 1.1 `siglip-vision-encoder.onnx`

- **Source Model:** [`google/siglip-base-patch16-224`](https://huggingface.co/google/siglip-base-patch16-224) on Hugging Face.
- Because the upstream Hugging Face repository ships PyTorch weights (`model.safetensors`), export only the vision tower once to ONNX (opset 17+) using the following Python snippet:

```python
from transformers import SiglipVisionModel, SiglipImageProcessor
import torch, torch.onnx

model = SiglipVisionModel.from_pretrained(
    "google/siglip-base-patch16-224")
model.eval()

dummy = torch.zeros(1, 3, 224, 224)
torch.onnx.export(
    model, dummy,
    "siglip-vision-encoder.onnx",
    input_names=["pixel_values"],
    output_names=["image_embeds"],
    opset_version=17,
    dynamic_axes={"pixel_values": {0: "batch"}})
```

Place the exported `siglip-vision-encoder.onnx` file in `models/`.

Compute its SHA-256 checksum (PowerShell):

```powershell
Get-FileHash .\models\siglip-vision-encoder.onnx -Algorithm SHA256
```

### 1.2 `category-prototypes.bin`

`category-prototypes.bin` contains the 6 precomputed, L2-normalised **SigLIP** embeddings (`6 × 768` IEEE-754 little-endian `float32` values = `18,432` bytes) corresponding to FOLIO's active photo categories in exact `categoryOrder`:

1. `Screenshots`
2. `NightAndMood`
3. `GoldenHour`
4. `SkyAndSea`
5. `PortraitShots`
6. `EverydayPhotos`

Prepare a folder of representative reference images organized with one subfolder per category matching those exact 6 names:

```text
reference_images/
├── Screenshots/
├── NightAndMood/
├── GoldenHour/
├── SkyAndSea/
├── PortraitShots/
└── EverydayPhotos/
```

Install dependencies and run [`tools/ComputePrototypes.py`](../tools/ComputePrototypes.py):

```powershell
pip install onnxruntime Pillow numpy
python tools/ComputePrototypes.py --images-dir path/to/reference_images
```

The script:
- Runs each reference image through `models/siglip-vision-encoder.onnx` (`224×224` RGB scaled to `[-1.0, 1.0]`).
- Prints per-category embedding norm statistics (`mean` and `std` across images).
- Averages embeddings per category and L2-normalises each category prototype vector (`norm ≈ 1.0`).
- Writes `models/category-prototypes.bin`.
- Prints the lowercase SHA-256 digest of `models/category-prototypes.bin` for [`models/manifest.json`](../models/manifest.json).

---

## Section 2 — Updating `manifest.json`

FOLIO enforces **fail-closed SHA-256 verification** (`Rules.md SEC-07`) via constant-time digest comparison before loading any ONNX session. While `models/manifest.json` contains placeholder `REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT` digests, AI classification stays disabled (`IsClassificationAvailable = false`, routing photos safely without crashing).

After generating both model artifacts:

1. Open `models/manifest.json`.
2. Replace `"sha256": "REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT"` on the `"siglip-vision-encoder"` entry with the lowercase 64-character SHA-256 of `models/siglip-vision-encoder.onnx`, and update `"expectedBytes"` to match the exact exported file byte size if different.
3. Replace `"sha256": "REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT"` on the `"category-prototypes"` entry with the lowercase 64-character SHA-256 printed by `tools/ComputePrototypes.py` (`"expectedBytes"` is `18432`).
4. Remove or update `"_acquisitionNote"` if distributing a finalized offline model pack.

---

## Section 3 — Verifying Acquisition

Run the model-gated integration test suite in Release configuration:

```powershell
dotnet test Folio.sln -c Release --filter "Category=RequiresModel"
```

**Expected result once weights and `models/manifest.json` checksums are in place:**
- **1 test passes:** `SigLipClassifier_WithVerifiedLocalModel_RunsAllGrey224TensorSuccessfully` (`0` failed, `0` skipped, non-NaN output confidence and all `6` category cosine similarities returned).

When placeholder digests (`REPLACE_WITH_*`) or missing artifact files are detected, that test returns early without failing normal developer CI runs.

---

## Section 4 — License Acknowledgement

- **Model Weights License:** Google **SigLIP** (`google/siglip-base-patch16-224`) is released under the **Apache License, Version 2.0**.
- **Hugging Face Model Card & Attribution URL:** <https://huggingface.co/google/siglip-base-patch16-224>
- **Distribution Notice:** You are responsible for verifying Apache 2.0 license compliance, attribution placement (such as FOLIO's **About** dialog / `NOTICE` / `License.rtf`), and export/redistribution suitability for your specific commercial or non-commercial distribution context before shipping binaries or bundled model packs.
