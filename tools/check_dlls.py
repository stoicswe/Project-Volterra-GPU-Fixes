#!/usr/bin/env python3
"""Sanity-check built proxy DLLs: x64-compatible machine type (ARM64EC DLLs
report AMD64 in the PE header), every export a game commonly imports, and,
when a generated export table is given, that every export the real DLL has is
present: ours as code, the rest as forwarders to System32.

Usage: python tools/check_dlls.py build/Release [build/generated]
"""
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from gen_exports import FORWARD_PREFIX, IMPLEMENTED, read_export_details  # noqa: E402

AMD64 = 0x8664


def machine(path):
    data = open(path, "rb").read(4096)
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    return struct.unpack_from("<H", data, pe + 4)[0]


def expected_forwards(generated, dll):
    """Names the generated header forwards (None when there is no header)."""
    header = os.path.join(generated, dll, "exports.h") if generated else None
    if not header or not os.path.exists(header):
        return None
    names = []
    for line in open(header, encoding="ascii"):
        if "/export:" not in line or "GLOBALROOT" not in line:
            continue
        names.append(line.split("/export:", 1)[1].split("=", 1)[0])
    return names


def main(folder, generated=None):
    ok = True
    for dll, required in IMPLEMENTED.items():
        path = os.path.join(folder, f"{dll}.dll")
        if not os.path.exists(path):
            print(f"MISSING {path}")
            ok = False
            continue
        m = machine(path)
        details = read_export_details(path)
        names = {n for _, n, _ in details if n}
        missing = [n for n in required if n not in names]
        forwarded_as_code = [n for n, f in ((n, f) for _, n, f in details) if n in required and f]
        print(f"{dll}.dll: machine=0x{m:04X} exports={len(details)} missing={missing or 'none'}")
        if m != AMD64 or missing or forwarded_as_code:
            if forwarded_as_code:
                print(f"  implemented exports are forwarders instead of our code: {forwarded_as_code}")
            ok = False

        want = expected_forwards(generated, dll)
        if want is None:
            continue
        fwd = {(n or f"#{o}"): f for o, n, f in details if f}
        target = f"{FORWARD_PREFIX}\\{dll}.dll."
        lost = [n for n in want if not n.startswith("__gw_ord") and n not in fwd]
        wrong = {n: f for n, f in fwd.items() if not f.startswith(target)}
        print(f"  forwarders: {len(fwd)} in the DLL, {len(want)} in the generated table")
        for n in lost[:20]:
            print(f"  LOST forwarder {n}")
        for n, f in list(wrong.items())[:20]:
            print(f"  WRONG forwarder {n} -> {f!r} (expected {target}{n})")
        if len(fwd) < len(want) or lost or wrong:
            ok = False
    if not ok:
        sys.exit("proxy DLL check failed")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else None)
