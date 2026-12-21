#!/usr/bin/env python3
"""
Extracts unencrypted Content/ game assets from a legally owned iOS StardewValley.ipa
into GameData/Content/ for use with StardewMobileHost.iOS.
"""

import argparse
import hashlib
import json
import sys
import zipfile
from pathlib import Path


def extract_content(ipa_path: Path, out_dir: Path, dry_run: bool = False) -> dict:
    with zipfile.ZipFile(ipa_path, "r") as zf:
        names = zf.namelist()
        app_dirs = sorted({n.split("/")[1] for n in names if n.startswith("Payload/") and ".app/" in n})
        if not app_dirs:
            raise RuntimeError("No Payload/*.app found in .ipa")
        prefix = f"Payload/{app_dirs[0]}/Content/"
        entries = [n for n in names if n.startswith(prefix) and not n.endswith("/")]

        total_bytes = 0
        ext_counts: dict[str, int] = {}
        content_out = out_dir / "Content"

        for entry in entries:
            rel = entry[len(prefix):]
            ext = Path(rel).suffix.lower() or "<none>"
            ext_counts[ext] = ext_counts.get(ext, 0) + 1
            info = zf.getinfo(entry)
            total_bytes += info.file_size
            if not dry_run:
                dst = content_out / rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(entry, "r") as src, open(dst, "wb") as out_f:
                    out_f.write(src.read())

        manifest = {
            "source_ipa": ipa_path.name,
            "app_bundle": app_dirs[0],
            "file_count": len(entries),
            "total_bytes": total_bytes,
            "extensions": dict(sorted(ext_counts.items())),
        }
        if not dry_run:
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "content-manifest.json").write_text(
                json.dumps(manifest, indent=2), encoding="utf-8"
            )
        return manifest


def main() -> None:
    parser = argparse.ArgumentParser(description="Extract Content/ from iOS StardewValley.ipa")
    parser.add_argument("ipa", type=Path, help="Path to StardewValley.ipa")
    parser.add_argument("-o", "--out", type=Path, default=Path("GameData"), help="Output directory (default: GameData)")
    parser.add_argument("--dry-run", action="store_true", help="Count and validate without writing files")
    args = parser.parse_args()

    res = extract_content(args.ipa, args.out, dry_run=args.dry_run)
    action = "Validated (dry-run)" if args.dry_run else f"Extracted to {args.out / 'Content'}"
    print(f"[OK] {action}: {res['file_count']} files ({res['total_bytes'] / (1024*1024):.1f} MB)")
    for ext, cnt in res["extensions"].items():
        print(f"  {ext:<10} : {cnt}")


if __name__ == "__main__":
    main()
