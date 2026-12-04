#!/usr/bin/env python3
"""
Computes normalized 6 x 768 float32 SigLIP category prototype embeddings from reference images
and writes models/category-prototypes.bin (Task 5.1B).

Usage:
    pip install onnxruntime Pillow numpy
    python tools/ComputePrototypes.py --images-dir path/to/images
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path
from typing import Iterable

DEFAULT_CATEGORY_ORDER = [
    "Screenshots",
    "NightAndMood",
    "GoldenHour",
    "SkyAndSea",
    "PortraitShots",
    "EverydayPhotos",
]

SUPPORTED_EXTENSIONS = {".jpg", ".jpeg", ".png", ".webp", ".bmp"}
IMAGE_SIZE = 224


def load_category_order(manifest_path: Path) -> list[str]:
    if not manifest_path.is_file():
        return list(DEFAULT_CATEGORY_ORDER)

    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        for entry in manifest.get("models", []):
            if entry.get("name") == "category-prototypes" and isinstance(entry.get("categoryOrder"), list):
                order = [str(item) for item in entry["categoryOrder"] if str(item).strip()]
                if order:
                    return order
    except Exception as exc:
        print(f"Warning: could not read categoryOrder from manifest ({exc}); using defaults.", file=sys.stderr)

    return list(DEFAULT_CATEGORY_ORDER)


def iter_image_files(category_dir: Path) -> Iterable[Path]:
    for entry in sorted(category_dir.iterdir()):
        if entry.is_file() and entry.suffix.lower() in SUPPORTED_EXTENSIONS:
            yield entry


def preprocess_image(image_path: Path, ImageModule, np):
    with ImageModule.open(image_path) as img:
        rgb = img.convert("RGB").resize((IMAGE_SIZE, IMAGE_SIZE), resample=ImageModule.Resampling.BILINEAR)
        arr = np.asarray(rgb, dtype=np.float32)

    # Match Folio.MediaWorker TensorExtractor: (pixel / 255.0 - 0.5) / 0.5 in NCHW [1, 3, 224, 224]
    normalized = (arr / 255.0 - 0.5) / 0.5
    nchw = np.transpose(normalized, (2, 0, 1))[np.newaxis, :, :, :]
    return np.ascontiguousarray(nchw, dtype=np.float32)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Compute FOLIO SigLIP category-prototypes.bin from reference category directories."
    )
    parser.add_argument(
        "--images-dir",
        required=True,
        type=Path,
        help="Root directory containing category subdirectories (Screenshots, NightAndMood, ...).",
    )
    repo_root = Path(__file__).resolve().parent.parent
    parser.add_argument(
        "--model",
        type=Path,
        default=repo_root / "models" / "siglip-vision-encoder.onnx",
        help="Path to exported siglip-vision-encoder.onnx.",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=repo_root / "models" / "category-prototypes.bin",
        help="Output path for flat float32 prototype matrix (default: models/category-prototypes.bin).",
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        default=repo_root / "models" / "manifest.json",
        help="Path to models/manifest.json for reading categoryOrder.",
    )

    args = parser.parse_args(argv)

    try:
        import numpy as np
        import onnxruntime as ort
        from PIL import Image
    except ImportError as exc:
        print(
            f"Missing dependency ({exc}). Install requirements with:\n"
            "  pip install onnxruntime Pillow numpy",
            file=sys.stderr,
        )
        return 1

    images_dir: Path = args.images_dir.resolve()
    model_path: Path = args.model.resolve()
    output_path: Path = args.output.resolve()
    manifest_path: Path = args.manifest.resolve()

    if not images_dir.is_dir():
        print(f"Error: --images-dir does not exist or is not a directory: {images_dir}", file=sys.stderr)
        return 1

    if not model_path.is_file():
        print(f"Error: ONNX vision model not found: {model_path}", file=sys.stderr)
        return 1

    category_order = load_category_order(manifest_path)

    for category in category_order:
        cat_dir = images_dir / category
        if not cat_dir.is_dir():
            print(
                f"Error: required category subdirectory missing: '{cat_dir}'\n"
                f"Expected exact category names: {', '.join(category_order)}",
                file=sys.stderr,
            )
            return 1

    session = ort.InferenceSession(str(model_path), providers=["CPUExecutionProvider"])
    input_name = session.get_inputs()[0].name if session.get_inputs() else "pixel_values"
    output_names = [o.name for o in session.get_outputs()]
    output_name = "image_embeds" if "image_embeds" in output_names else output_names[0]

    prototypes = []
    print("Computing SigLIP category prototypes:")

    for category in category_order:
        cat_dir = images_dir / category
        image_paths = list(iter_image_files(cat_dir))
        if not image_paths:
            print(f"Error: category '{category}' contains no supported images ({cat_dir}).", file=sys.stderr)
            return 1

        embeddings = []
        raw_norms = []

        for img_path in image_paths:
            tensor = preprocess_image(img_path, Image, np)
            outputs = session.run([output_name], {input_name: tensor})
            vec = np.asarray(outputs[0], dtype=np.float64).reshape(-1)
            norm = float(np.linalg.norm(vec))
            if not np.isfinite(norm) or norm <= 1e-12:
                print(f"Warning: skipping degenerate embedding for {img_path.name}", file=sys.stderr)
                continue

            raw_norms.append(norm)
            embeddings.append(vec / norm)

        if not embeddings:
            print(f"Error: no valid embeddings produced for category '{category}'.", file=sys.stderr)
            return 1

        norm_arr = np.asarray(raw_norms, dtype=np.float64)
        mean_vec = np.mean(np.stack(embeddings, axis=0), axis=0)
        mean_norm = float(np.linalg.norm(mean_vec))
        if not np.isfinite(mean_norm) or mean_norm <= 1e-12:
            print(f"Error: averaged prototype vector for '{category}' collapsed to zero norm.", file=sys.stderr)
            return 1

        unit_proto = (mean_vec / mean_norm).astype(np.float32)
        final_norm = float(np.linalg.norm(unit_proto.astype(np.float64)))
        prototypes.append(unit_proto)

        print(
            f"  - {category:15s}: count={len(embeddings):3d}, "
            f"raw_norm_mean={float(np.mean(norm_arr)):.4f}, "
            f"raw_norm_std={float(np.std(norm_arr)):.4f}, "
            f"final_prototype_norm={final_norm:.6f}"
        )

    matrix = np.ascontiguousarray(np.stack(prototypes, axis=0), dtype="<f4")
    output_path.parent.mkdir(parents=True, exist_ok=True)
    raw_bytes = matrix.tobytes(order="C")
    output_path.write_bytes(raw_bytes)

    sha256_hex = hashlib.sha256(raw_bytes).hexdigest().lower()
    print(f"\nWrote prototypes: {output_path} ({matrix.shape[0]} x {matrix.shape[1]} float32, {len(raw_bytes)} bytes)")
    print(f"SHA-256 ({output_path.name}): {sha256_hex}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
