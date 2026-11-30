"""Normalize a JPRM ZIP's image metadata for Jellyfin's installed plugin manifest."""

import json
import os
import sys
import tempfile
import zipfile
from pathlib import Path


def main() -> None:
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python scripts/fix_jellyfin_image_meta.py <plugin.zip>")

    archive = Path(sys.argv[1]).resolve()
    if not archive.is_file():
        raise SystemExit(f"Plugin archive not found: {archive}")

    with zipfile.ZipFile(archive, "r") as source:
        entries = [(item, source.read(item.filename)) for item in source.infolist()]

    meta_entry = next((item for item, _ in entries if item.filename == "meta.json"), None)
    if meta_entry is None:
        raise SystemExit("Plugin archive does not contain meta.json")

    meta_bytes = next(data for item, data in entries if item.filename == "meta.json")
    manifest = json.loads(meta_bytes)
    image_path = manifest.pop("imagePath", None)
    if image_path is None:
        image_path = manifest.get("image")
    manifest.pop("image", None)
    if not image_path:
        raise SystemExit("Plugin metadata does not define an image")
    if image_path not in {item.filename for item, _ in entries}:
        raise SystemExit(f"Plugin image is missing from archive: {image_path}")
    manifest["imagePath"] = image_path
    updated_meta = json.dumps(manifest, indent=4).encode("utf-8")

    fd, temporary_name = tempfile.mkstemp(suffix=".zip", dir=archive.parent)
    os.close(fd)
    try:
        with zipfile.ZipFile(temporary_name, "w", zipfile.ZIP_DEFLATED) as target:
            for item, data in entries:
                target.writestr(item, updated_meta if item.filename == "meta.json" else data)
        os.replace(temporary_name, archive)
    finally:
        if os.path.exists(temporary_name):
            os.remove(temporary_name)

    print(f"Updated Jellyfin imagePath metadata in {archive}")


if __name__ == "__main__":
    main()
