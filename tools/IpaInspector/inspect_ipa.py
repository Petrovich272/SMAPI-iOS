#!/usr/bin/env python3
"""
Phase 0 Forensic Inspector for Stardew Valley iOS .ipa
Inspects Info.plist, Mach-O headers (load commands, FairPlay cryptid, segments),
and .NET PE/CLI metadata & IL method bodies inside managed DLLs.
"""

import io
import os
import plistlib
import re
import struct
import sys
import zipfile
from pathlib import Path


# --- Mach-O Constants ---
MH_MAGIC_64 = 0xFEEDFACF
FAT_MAGIC = 0xCAFEBABE
FAT_CIGAM = 0xBEBAFECA

LC_SEGMENT_64 = 0x19
LC_SYMTAB = 0x02
LC_DYSYMTAB = 0x0B
LC_LOAD_DYLIB = 0x0C
LC_ID_DYLIB = 0x0D
LC_LOAD_WEAK_DYLIB = 0x80000018
LC_RPATH = 0x8000001C
LC_ENCRYPTION_INFO_64 = 0x2C
LC_BUILD_VERSION = 0x32
LC_VERSION_MIN_IPHONEOS = 0x25
LC_DYLD_INFO_ONLY = 0x80000022
LC_DYLD_EXPORTS_TRIE = 0x80000033
LC_DYLD_CHAINED_FIXUPS = 0x80000034


def inspect_macho(data: bytes, name: str) -> dict:
    info = {
        "name": name,
        "size": len(data),
        "arch": "unknown",
        "cryptid": None,
        "cryptoff": None,
        "cryptsize": None,
        "dylibs": [],
        "rpaths": [],
        "segments": [],
        "symtab_nsyms": 0,
        "mono_strings": [],
        "interp_hints": [],
    }
    if len(data) < 32:
        return info

    magic = struct.unpack_from("<I", data, 0)[0]
    offset = 0
    if magic in (FAT_MAGIC, FAT_CIGAM):
        nfat = struct.unpack_from(">I", data, 4)[0]
        info["arch"] = f"FAT ({nfat} slices)"
        # Take first slice
        _, _, slice_off, _, _ = struct.unpack_from(">IIIII", data, 8)
        offset = slice_off
        magic = struct.unpack_from("<I", data, offset)[0]

    if magic != MH_MAGIC_64:
        info["arch"] = f"Non-MachO64 (magic=0x{magic:08x})"
        return info

    cputype, cpusubtype, filetype, ncmds, sizeofcmds, flags, _ = struct.unpack_from(
        "<IIIIIII", data, offset + 4
    )
    info["arch"] = f"arm64 (cputype=0x{cputype:x}, filetype={filetype})"
    cmd_off = offset + 32

    for _ in range(ncmds):
        cmd, cmdsize = struct.unpack_from("<II", data, cmd_off)
        if cmd == LC_SEGMENT_64:
            segname = data[cmd_off + 8 : cmd_off + 24].split(b"\x00", 1)[0].decode("ascii", "replace")
            vmaddr, vmsize, fileoff, filesize = struct.unpack_from("<QQQQ", data, cmd_off + 24)
            info["segments"].append(
                {"name": segname, "fileoff": fileoff, "filesize": filesize, "vmsize": vmsize}
            )
        elif cmd in (LC_LOAD_DYLIB, LC_LOAD_WEAK_DYLIB):
            str_off = struct.unpack_from("<I", data, cmd_off + 8)[0]
            raw = data[cmd_off + str_off : cmd_off + cmdsize].split(b"\x00", 1)[0]
            prefix = "[WEAK] " if cmd == LC_LOAD_WEAK_DYLIB else ""
            info["dylibs"].append(prefix + raw.decode("utf-8", "replace"))
        elif cmd == LC_RPATH:
            str_off = struct.unpack_from("<I", data, cmd_off + 8)[0]
            raw = data[cmd_off + str_off : cmd_off + cmdsize].split(b"\x00", 1)[0]
            info["rpaths"].append(raw.decode("utf-8", "replace"))
        elif cmd == LC_ENCRYPTION_INFO_64:
            cryptoff, cryptsize, cryptid = struct.unpack_from("<III", data, cmd_off + 8)
            info["cryptoff"] = cryptoff
            info["cryptsize"] = cryptsize
            info["cryptid"] = cryptid
        elif cmd == LC_SYMTAB:
            symoff, nsyms, stroff, strsize = struct.unpack_from("<IIII", data, cmd_off + 8)
            info["symtab_nsyms"] = nsyms
            if stroff + strsize <= len(data):
                strtab = data[stroff : stroff + strsize]
                for kw in [
                    b"mono_ee_interp",
                    b"mono_interp",
                    b"mono_jit_set_aot_mode",
                    b"mono_jit_init",
                    b"xamarin_main",
                    b"libmonosgen",
                    b"MONO_AOT_MODE",
                ]:
                    matches = re.findall(rb"[A-Za-z0-9_.-]*" + kw + rb"[A-Za-z0-9_.-]*", strtab)
                    if matches:
                        info["interp_hints"].extend(
                            sorted({m.decode("ascii", "replace") for m in matches[:10]})
                        )
        cmd_off += cmdsize

    # Scan unencrypted portions (outside [cryptoff, cryptoff+cryptsize]) for runtime version strings
    c_start = info["cryptoff"] or 0
    c_end = c_start + (info["cryptsize"] or 0)
    unencrypted_chunks = []
    if c_start > 0:
        unencrypted_chunks.append(data[:c_start])
    if c_end < len(data):
        unencrypted_chunks.append(data[c_end:])
    haystack = b"\n".join(unencrypted_chunks)

    for pat in [
        rb"Mono JIT compiler version [^\x00\r\n]{1,120}",
        rb"net[0-9]+\.[0-9]+-ios[^\x00\r\n]{0,40}",
        rb"Microsoft\.iOS[^\x00\r\n]{0,60}",
        rb"mono_ee_interp[A-Za-z0-9_]*",
        rb"mono_interp_[A-Za-z0-9_]*",
        rb"aot-only[^\x00\r\n]{0,40}",
        rb"Xamarin\.iOS[^\x00\r\n]{0,60}",
    ]:
        found = re.findall(pat, haystack)
        for f in found[:8]:
            s = f.decode("ascii", "replace")
            if s not in info["mono_strings"]:
                info["mono_strings"].append(s)

    return info


# --- .NET PE/CLI Metadata & IL Inspector ---
def rva_to_offset(rva: int, sections: list[tuple[int, int, int, int]]) -> int | None:
    for vaddr, vsize, raw_ptr, raw_size in sections:
        size = max(vsize, raw_size)
        if vaddr <= rva < vaddr + size:
            return raw_ptr + (rva - vaddr)
    return None


def inspect_dotnet_dll(data: bytes, name: str) -> dict:
    res = {
        "name": name,
        "size": len(data),
        "valid_pe": False,
        "clr_version": None,
        "target_frameworks": [],
        "total_methods": 0,
        "methods_with_rva": 0,
        "methods_tiny_il": 0,
        "methods_fat_il": 0,
        "methods_stub_like": 0,
        "methods_rich_il": 0,
        "sample_il_sizes": [],
        "error": None,
    }
    try:
        if len(data) < 0x100 or data[:2] != b"MZ":
            res["error"] = "Not MZ"
            return res
        pe_off = struct.unpack_from("<I", data, 0x3C)[0]
        if data[pe_off : pe_off + 4] != b"PE\x00\x00":
            res["error"] = "Not PE"
            return res
        res["valid_pe"] = True

        num_sections = struct.unpack_from("<H", data, pe_off + 6)[0]
        opt_hdr_size = struct.unpack_from("<H", data, pe_off + 20)[0]
        opt_off = pe_off + 24
        opt_magic = struct.unpack_from("<H", data, opt_off)[0]
        dd_off = opt_off + (96 if opt_magic == 0x10B else 112)
        # DataDirectory[14] = CLR Runtime Header
        clr_rva, clr_size = struct.unpack_from("<II", data, dd_off + 14 * 8)

        sec_off = opt_off + opt_hdr_size
        sections = []
        for i in range(num_sections):
            s = sec_off + i * 40
            vsize, vaddr, raw_size, raw_ptr = struct.unpack_from("<IIII", data, s + 8)
            sections.append((vaddr, vsize, raw_ptr, raw_size))

        # Quick string scan for TargetFrameworkAttribute & .NET version
        for m in re.findall(rb"\.NETCoreApp,Version=v[0-9.]+|\.NETStandard,Version=v[0-9.]+|net[0-9]+\.[0-9]+-ios[0-9.]*", data):
            s = m.decode("ascii", "replace")
            if s not in res["target_frameworks"]:
                res["target_frameworks"].append(s)

        if clr_rva == 0:
            res["error"] = "No CLR header"
            return res

        clr_off = rva_to_offset(clr_rva, sections)
        if clr_off is None:
            res["error"] = "Invalid CLR RVA"
            return res

        md_rva, md_size = struct.unpack_from("<II", data, clr_off + 8)
        md_off = rva_to_offset(md_rva, sections)
        if md_off is None or data[md_off : md_off + 4] != b"BSJB":
            res["error"] = "Invalid metadata root (no BSJB)"
            return res

        ver_len = struct.unpack_from("<I", data, md_off + 12)[0]
        res["clr_version"] = data[md_off + 16 : md_off + 16 + ver_len].rstrip(b"\x00").decode("utf-8", "replace")

        pos = md_off + 16 + ((ver_len + 3) & ~3)
        pos += 2  # flags
        num_streams = struct.unpack_from("<H", data, pos)[0]
        pos += 2

        tilde_off = None
        for _ in range(num_streams):
            s_off, s_size = struct.unpack_from("<II", data, pos)
            pos += 8
            end = data.index(b"\x00", pos)
            s_name = data[pos:end].decode("ascii", "replace")
            pos = (end + 4) & ~3
            if s_name in ("#~", "#-"):
                tilde_off = md_off + s_off

        if tilde_off is None:
            res["error"] = "No #~ stream"
            return res

        # Parse #~ header to locate MethodDef table (table index 6)
        heap_sizes = data[tilde_off + 6]
        str_idx = 4 if (heap_sizes & 0x01) else 2
        guid_idx = 4 if (heap_sizes & 0x02) else 2
        blob_idx = 4 if (heap_sizes & 0x04) else 2

        valid_mask = struct.unpack_from("<Q", data, tilde_off + 8)[0]
        t_pos = tilde_off + 24
        row_counts = {}
        for tid in range(64):
            if (valid_mask >> tid) & 1:
                row_counts[tid] = struct.unpack_from("<I", data, t_pos)[0]
                t_pos += 4

        def coded_size(tables: list[int], tag_bits: int) -> int:
            mx = max((row_counts.get(t, 0) for t in tables), default=0)
            return 2 if mx < (1 << (16 - tag_bits)) else 4

        def tbl_idx(tid: int) -> int:
            return 2 if row_counts.get(tid, 0) < 65536 else 4

        # Row sizes for tables 0..5 so we can skip directly to table 6 (MethodDef)
        row_sizes = {
            0: 2 + str_idx + guid_idx * 3,  # Module
            1: coded_size([0, 0x1A, 0x23, 1], 2) + str_idx * 2,  # TypeRef
            2: 4 + str_idx * 2 + coded_size([2, 1, 0x1B], 2) + tbl_idx(4) + tbl_idx(6),  # TypeDef
            3: tbl_idx(4),  # FieldPtr
            4: 2 + str_idx + blob_idx,  # Field
            5: tbl_idx(6),  # MethodPtr
            6: 4 + 2 + 2 + str_idx + blob_idx + tbl_idx(8),  # MethodDef
        }

        cur = t_pos
        for tid in range(6):
            if tid in row_counts:
                cur += row_counts[tid] * row_sizes[tid]

        method_count = row_counts.get(6, 0)
        res["total_methods"] = method_count
        m_row_size = row_sizes[6]

        for i in range(method_count):
            m_rva = struct.unpack_from("<I", data, cur + i * m_row_size)[0]
            if m_rva == 0:
                continue
            res["methods_with_rva"] += 1
            m_off = rva_to_offset(m_rva, sections)
            if m_off is None or m_off >= len(data):
                continue
            hdr0 = data[m_off]
            fmt = hdr0 & 0x03
            if fmt == 0x02:  # Tiny header
                code_size = hdr0 >> 2
                res["methods_tiny_il"] += 1
                il_bytes = data[m_off + 1 : m_off + 1 + code_size]
            elif fmt == 0x03:  # Fat header
                code_size = struct.unpack_from("<I", data, m_off + 4)[0]
                res["methods_fat_il"] += 1
                il_bytes = data[m_off + 12 : m_off + 12 + code_size]
            else:
                continue

            if len(res["sample_il_sizes"]) < 20:
                res["sample_il_sizes"].append(code_size)

            # Heuristic: AOT-stripped stubs are typically 1-byte `ret` (0x2A) or `ldnull; throw` (<= 6 bytes ending in 0x7A)
            if code_size <= 1 or (code_size <= 6 and il_bytes.endswith(b"\x7a")):
                res["methods_stub_like"] += 1
            elif code_size >= 16:
                res["methods_rich_il"] += 1

    except Exception as e:
        res["error"] = str(e)
    return res


def main():
    if len(sys.argv) < 2:
        print("Usage: python inspect_ipa.py <path-to-ipa>")
        sys.exit(1)

    ipa_path = Path(sys.argv[1])
    with zipfile.ZipFile(ipa_path, "r") as zf:
        names = zf.namelist()
        app_dirs = sorted({n.split("/")[1] for n in names if n.startswith("Payload/") and ".app/" in n})
        app_prefix = f"Payload/{app_dirs[0]}/" if app_dirs else ""
        print(f"=== IPA FORENSIC REPORT: {ipa_path.name} ({ipa_path.stat().st_size:,} bytes) ===")
        print(f"App bundle: {app_prefix}")

        # 1. Info.plist
        plist_path = app_prefix + "Info.plist"
        if plist_path in names:
            pl = plistlib.loads(zf.read(plist_path))
            print("\n--- [1] Info.plist ---")
            for k in [
                "CFBundleIdentifier",
                "CFBundleExecutable",
                "CFBundleShortVersionString",
                "CFBundleVersion",
                "MinimumOSVersion",
                "DTPlatformVersion",
                "DTSDKName",
                "DTXcode",
                "UIFileSharingEnabled",
                "LSSupportsOpeningDocumentsInPlace",
            ]:
                if k in pl:
                    print(f"  {k}: {pl[k]}")
            exec_name = pl.get("CFBundleExecutable", "StardewValley")
        else:
            exec_name = "StardewValley"

        # 2. Bundle inventory
        content_files = [n for n in names if n.startswith(app_prefix + "Content/") and not n.endswith("/")]
        dll_files = sorted(n for n in names if n.startswith(app_prefix) and n.lower().endswith(".dll"))
        aot_files = sorted(n for n in names if n.startswith(app_prefix) and ".aotdata" in n.lower())
        fw_files = sorted(n for n in names if n.startswith(app_prefix + "Frameworks/") and not n.endswith("/"))
        print("\n--- [2] Bundle Inventory ---")
        print(f"  Content/ files : {len(content_files)}")
        print(f"  Managed .dll   : {len(dll_files)}")
        print(f"  .aotdata files : {len(aot_files)}")
        print(f"  Frameworks/    : {len(fw_files)}")
        for f in fw_files:
            print(f"    - {f[len(app_prefix):]} ({zf.getinfo(f).file_size:,} B)")

        # 3. Mach-O inspection
        exec_entry = app_prefix + exec_name
        print(f"\n--- [3] Main Mach-O Binary: {exec_name} ---")
        macho = inspect_macho(zf.read(exec_entry), exec_name)
        print(f"  Size     : {macho['size']:,} bytes")
        print(f"  Arch     : {macho['arch']}")
        print(f"  FairPlay : cryptid={macho['cryptid']}, cryptoff={macho['cryptoff']}, cryptsize={macho['cryptsize']}")
        print(f"  Symtab   : {macho['symtab_nsyms']} symbols")
        print("  Segments :")
        for seg in macho["segments"]:
            print(f"    - {seg['name']:<16} fileoff=0x{seg['fileoff']:08x} filesize={seg['filesize']:>10,} vmsize={seg['vmsize']:>10,}")
        print(f"  LC_RPATH : {macho['rpaths']}")
        print("  Linked dylibs:")
        for d in macho["dylibs"]:
            print(f"    - {d}")
        print("  Mono / Runtime hints in unencrypted data:")
        for s in macho["mono_strings"][:25]:
            print(f"    - {s}")
        if macho["interp_hints"]:
            print("  Symtab Mono/Interp symbols:")
            for s in sorted(set(macho["interp_hints"]))[:25]:
                print(f"    - {s}")

        # 4. Managed DLL & IL body inspection
        print("\n--- [4] Managed .NET Assemblies & IL Integrity Check ---")
        key_dlls = [
            "StardewValley.dll",
            "StardewValley.GameData.dll",
            "MonoGame.Framework.dll",
            "xTile.dll",
            "Lidgren.Network.dll",
            "Microsoft.iOS.dll",
            "Microsoft.Maui.Graphics.dll",
            "SkiaSharp.dll",
            "System.Private.CoreLib.dll",
        ]
        for dll_name in key_dlls:
            entry = app_prefix + dll_name
            if entry not in names:
                continue
            r = inspect_dotnet_dll(zf.read(entry), dll_name)
            print(
                f"  {r['name']:<30} size={r['size']:>9,} | clr={r['clr_version']} | "
                f"methods={r['total_methods']:>6} (withRVA={r['methods_with_rva']:>6}, "
                f"tiny={r['methods_tiny_il']:>5}, fat={r['methods_fat_il']:>5}, "
                f"rich>=16B={r['methods_rich_il']:>5}, stubLike={r['methods_stub_like']:>5})"
            )
            if r["target_frameworks"]:
                print(f"      TargetFrameworks: {', '.join(r['target_frameworks'])}")
            if r["error"]:
                print(f"      ERROR: {r['error']}")

        print("\n--- [5] All .dll files in bundle ---")
        for d in dll_files:
            short = d[len(app_prefix):]
            print(f"  {zf.getinfo(d).file_size:>10,}  {short}")


if __name__ == "__main__":
    main()
