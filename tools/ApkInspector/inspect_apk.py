#!/usr/bin/env python3
"""
Phase 1.4 Inspector & Extractor for Android Stardew Valley 1.6.x APK / XAPK / APKS.
Supports:
  - Direct assemblies/*.dll inside APK
  - Xamarin / .NET Android AssemblyStore v1 (assemblies/assemblies.blob)
  - .NET 8/9 Android AssemblyStore v2 inside ELF (lib/*/libassemblies.*.blob.so, XABA v2)
  - Built-in pure-Python LZ4 block decompressor for XALZ-compressed .NET Android DLLs
Outputs:
  - Exact live IL count in StardewValley.dll
  - Complete audit of Android/Java/Mono.Android TypeRefs required by StardewMobile.AndroidShim
"""

import argparse
import io
import struct
import sys
import zipfile
from pathlib import Path

XABA_MAGIC = b"XABA"
XALZ_MAGIC = b"XALZ"


def lz4_decompress_block(src: bytes, uncompressed_size: int) -> bytes:
    """Minimal pure-Python LZ4 block decompressor for XALZ assemblies."""
    out = bytearray()
    i = 0
    n = len(src)
    while i < n:
        token = src[i]
        i += 1
        lit_len = token >> 4
        if lit_len == 15:
            while i < n:
                b = src[i]
                i += 1
                lit_len += b
                if b != 255:
                    break
        out.extend(src[i : i + lit_len])
        i += lit_len
        if i >= n:
            break
        offset = struct.unpack_from("<H", src, i)[0]
        i += 2
        if offset == 0:
            raise ValueError("Invalid LZ4 offset 0")
        match_len = (token & 0x0F) + 4
        if (token & 0x0F) == 15:
            while i < n:
                b = src[i]
                i += 1
                match_len += b
                if b != 255:
                    break
        start = len(out) - offset
        for j in range(match_len):
            out.append(out[start + j])
    if len(out) != uncompressed_size:
        raise ValueError(f"LZ4 size mismatch: got {len(out)}, expected {uncompressed_size}")
    return bytes(out)


def maybe_decompress_xalz(data: bytes) -> bytes:
    if len(data) >= 12 and data[:4] == XALZ_MAGIC:
        _desc_idx, uncomp_len = struct.unpack_from("<II", data, 4)
        return lz4_decompress_block(data[12:], uncomp_len)
    return data


def read_pe_module_name(data: bytes) -> str | None:
    """Reads the .NET Module table Name (e.g. 'StardewValley.dll') directly from PE metadata."""
    try:
        if len(data) < 0x100 or data[:2] != b"MZ":
            return None
        pe_off = struct.unpack_from("<I", data, 0x3C)[0]
        nsec = struct.unpack_from("<H", data, pe_off + 6)[0]
        optsz = struct.unpack_from("<H", data, pe_off + 20)[0]
        opt_off = pe_off + 24
        magic = struct.unpack_from("<H", data, opt_off)[0]
        dd_off = opt_off + (96 if magic == 0x10B else 112)
        clr_rva, _ = struct.unpack_from("<II", data, dd_off + 14 * 8)
        sec_off = opt_off + optsz
        secs = [struct.unpack_from("<IIII", data, sec_off + i * 40 + 8) for i in range(nsec)]

        def r2o(rva: int):
            for vs, va, rs, rp in secs:
                if va <= rva < va + max(vs, rs):
                    return rp + (rva - va)
            return None

        md_rva, _ = struct.unpack_from("<II", data, r2o(clr_rva) + 8)
        md_off = r2o(md_rva)
        vlen = struct.unpack_from("<I", data, md_off + 12)[0]
        pos = md_off + 16 + ((vlen + 3) & ~3) + 2
        nstreams = struct.unpack_from("<H", data, pos)[0]
        pos += 2
        streams = {}
        for _ in range(nstreams):
            soff, ssize = struct.unpack_from("<II", data, pos)
            pos += 8
            end = data.index(b"\x00", pos)
            streams[data[pos:end].decode("ascii")] = (md_off + soff, ssize)
            pos = (end + 4) & ~3

        str_off, _ = streams["#Strings"]
        t_off, _ = streams["#~"]
        hs = data[t_off + 6]
        si = 4 if hs & 1 else 2
        vmask = struct.unpack_from("<Q", data, t_off + 8)[0]
        p = t_off + 24
        for tid in range(64):
            if (vmask >> tid) & 1:
                p += 4
        # Table 0 (Module): Generation (2B) + Name (si)
        name_idx = struct.unpack_from("<H" if si == 2 else "<I", data, p + 2)[0]
        end = data.index(b"\x00", str_off + name_idx)
        return data[str_off + name_idx : end].decode("utf-8", "replace")
    except Exception:
        return None


def unpack_xaba_store(raw_blob: bytes, manifest_text: str = "") -> dict[str, bytes]:
    """Unpacks Xamarin/.NET Android AssemblyStore v1 & v2 (including ELF-wrapped blob.so)."""
    idx = raw_blob.find(XABA_MAGIC)
    if idx < 0:
        raise ValueError("XABA magic not found in blob")
    blob = raw_blob[idx:]
    version_raw, local_count, global_count, field4 = struct.unpack_from("<IIII", blob, 4)
    ver_minor = version_raw & 0xFFFF

    idx_to_name: dict[int, str] = {}
    if manifest_text:
        for line in manifest_text.splitlines():
            parts = line.strip().split()
            if len(parts) >= 5 and parts[0].startswith("0x"):
                try:
                    blob_id = int(parts[2])
                    blob_idx = int(parts[3])
                    name = parts[4]
                    if ver_minor == 1 and blob_id == field4:
                        idx_to_name[blob_idx] = name if name.endswith(".dll") else name + ".dll"
                except ValueError:
                    continue

    # v1: descriptors immediately follow 20-byte header; v2: descriptors follow 20 + index_size (field4)
    pos = 20 if ver_minor == 1 else (20 + field4)
    assemblies: dict[str, bytes] = {}
    for i in range(local_count):
        mapping_idx, data_off, data_sz, _, _, _, _ = struct.unpack_from("<7I", blob, pos)
        pos += 28
        dll_bytes = maybe_decompress_xalz(blob[data_off : data_off + data_sz])
        name = idx_to_name.get(i) or read_pe_module_name(dll_bytes) or f"assembly_{i}.dll"
        assemblies[name] = dll_bytes
    return assemblies


def collect_dlls_from_apk(apk_path: Path) -> dict[str, bytes]:
    dlls: dict[str, bytes] = {}

    def scan_zip(zf: zipfile.ZipFile) -> None:
        names = zf.namelist()
        nested_apks = [n for n in names if n.lower().endswith(".apk")]
        if nested_apks and not any("assemblies" in n.lower() for n in names):
            for nested in nested_apks:
                with zipfile.ZipFile(io.BytesIO(zf.read(nested)), "r") as nzf:
                    scan_zip(nzf)
            return

        # 1. Classic assemblies/*.dll
        for n in names:
            if n.startswith("assemblies/") and n.lower().endswith(".dll"):
                dlls[Path(n).name] = maybe_decompress_xalz(zf.read(n))

        # 2. AssemblyStore v1 (assemblies/*.blob) & v2 (lib/*/libassemblies.*.blob.so)
        manifest_entry = next((n for n in names if n.endswith("assemblies.manifest")), None)
        manifest_text = zf.read(manifest_entry).decode("utf-8", "replace") if manifest_entry else ""
        for n in names:
            if "assemblies" in n.lower() and (n.endswith(".blob") or n.endswith(".blob.so")):
                raw = zf.read(n)
                if XABA_MAGIC in raw[:65536]:
                    dlls.update(unpack_xaba_store(raw, manifest_text))

    with zipfile.ZipFile(apk_path, "r") as root_zf:
        scan_zip(root_zf)
    return dlls


def audit_dotnet_dll(data: bytes) -> dict:
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    nsec = struct.unpack_from("<H", data, pe_off + 6)[0]
    optsz = struct.unpack_from("<H", data, pe_off + 20)[0]
    opt_off = pe_off + 24
    magic = struct.unpack_from("<H", data, opt_off)[0]
    dd_off = opt_off + (96 if magic == 0x10B else 112)
    clr_rva, _ = struct.unpack_from("<II", data, dd_off + 14 * 8)
    sec_off = opt_off + optsz
    secs = []
    for i in range(nsec):
        s = sec_off + i * 40
        vsize, vaddr, rsize, rptr = struct.unpack_from("<IIII", data, s + 8)
        secs.append((vaddr, vsize, rptr, rsize))

    def r2o(rva: int):
        for va, vs, rp, rs in secs:
            if va <= rva < va + max(vs, rs):
                return rp + (rva - va)
        return None

    clr_off = r2o(clr_rva)
    md_rva, _ = struct.unpack_from("<II", data, clr_off + 8)
    md_off = r2o(md_rva)
    vlen = struct.unpack_from("<I", data, md_off + 12)[0]
    pos = md_off + 16 + ((vlen + 3) & ~3) + 2
    nstreams = struct.unpack_from("<H", data, pos)[0]
    pos += 2
    streams = {}
    for _ in range(nstreams):
        soff, ssize = struct.unpack_from("<II", data, pos)
        pos += 8
        end = data.index(b"\x00", pos)
        sname = data[pos:end].decode("ascii")
        pos = (end + 4) & ~3
        streams[sname] = (md_off + soff, ssize)

    str_off, _ = streams["#Strings"]

    def get_str(idx: int) -> str:
        end = data.index(b"\x00", str_off + idx)
        return data[str_off + idx : end].decode("utf-8", "replace")

    t_off, _ = streams["#~"]
    hs = data[t_off + 6]
    si = 4 if hs & 1 else 2
    gi = 4 if hs & 2 else 2
    bi = 4 if hs & 4 else 2
    vmask = struct.unpack_from("<Q", data, t_off + 8)[0]
    p = t_off + 24
    rc = {}
    for tid in range(64):
        if (vmask >> tid) & 1:
            rc[tid] = struct.unpack_from("<I", data, p)[0]
            p += 4

    def cs(tbls, bits):
        return 2 if max((rc.get(t, 0) for t in tbls), default=0) < (1 << (16 - bits)) else 4

    def ti(tid):
        return 2 if rc.get(tid, 0) < 65536 else 4

    row_sizes = {
        0: 2 + si + gi * 3,
        1: cs([0, 0x1A, 0x23, 1], 2) + si * 2,
        2: 4 + si * 2 + cs([2, 1, 0x1B], 2) + ti(4) + ti(6),
        3: ti(4),
        4: 2 + si + bi,
        5: ti(6),
        6: 4 + 2 + 2 + si + bi + ti(8),
    }

    cur = p + rc.get(0, 0) * row_sizes[0]
    tr_scope_sz = cs([0, 0x1A, 0x23, 1], 2)
    android_refs = []
    for i in range(rc.get(1, 0)):
        r = cur + i * row_sizes[1]
        name_i = struct.unpack_from("<H" if si == 2 else "<I", data, r + tr_scope_sz)[0]
        ns_i = struct.unpack_from("<H" if si == 2 else "<I", data, r + tr_scope_sz + si)[0]
        ns = get_str(ns_i)
        nm = get_str(name_i)
        if any(ns.startswith(pref) for pref in ("Android", "Java", "Javax", "Org.Apache", "Xamarin", "Google", "AndroidX")):
            android_refs.append(f"{ns}.{nm}")

    m_cur = p
    for tid in range(6):
        m_cur += rc.get(tid, 0) * row_sizes[tid]

    total_m = rc.get(6, 0)
    rich_il = 0
    stub_il = 0
    for i in range(total_m):
        rva = struct.unpack_from("<I", data, m_cur + i * row_sizes[6])[0]
        if rva == 0:
            continue
        off = r2o(rva)
        if off is None:
            continue
        h0 = data[off]
        if (h0 & 3) == 2:
            sz = h0 >> 2
            if sz <= 1:
                stub_il += 1
            elif sz >= 16:
                rich_il += 1
        elif (h0 & 3) == 3:
            rich_il += 1

    return {
        "total_methods": total_m,
        "rich_il": rich_il,
        "stub_il": stub_il,
        "android_typerefs": sorted(set(android_refs)),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Inspect Android Stardew Valley APK/APKS for Method 2 (Mobile-Rehost)")
    parser.add_argument("apk", type=Path, help="Path to Android .apk / .xapk / .apks")
    parser.add_argument("--extract", type=Path, default=None, help="Optional dir to extract live DLLs")
    args = parser.parse_args()

    dlls = collect_dlls_from_apk(args.apk)
    print(f"Found {len(dlls)} managed assemblies in {args.apk.name}")
    if args.extract:
        args.extract.mkdir(parents=True, exist_ok=True)
        for name, raw in dlls.items():
            (args.extract / name).write_bytes(raw)
        print(f"Extracted all {len(dlls)} assemblies to {args.extract}")

    target = next((k for k in dlls if k.lower() == "stardewvalley.dll"), None)
    if not target:
        print("[ERROR] StardewValley.dll not found in APK!")
        sys.exit(1)

    audit = audit_dotnet_dll(dlls[target])
    print(f"\n=== {target} ({len(dlls[target]):,} bytes) ===")
    print(f"  Total methods     : {audit['total_methods']}")
    print(f"  Rich live IL      : {audit['rich_il']}  (stub-like: {audit['stub_il']})")
    print(f"  Android/Java refs : {len(audit['android_typerefs'])}")
    for ref in audit["android_typerefs"]:
        print(f"    - {ref}")


if __name__ == "__main__":
    main()
