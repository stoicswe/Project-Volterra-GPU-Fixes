#!/usr/bin/env python3
"""Sanity-check built proxy DLLs: x64-compatible machine type (ARM64EC DLLs
report AMD64 in the PE header) and every export a game commonly imports.

Usage: python tools/check_dlls.py build/Release
"""
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from gen_exports import IMPLEMENTED, read_exports  # noqa: E402

AMD64 = 0x8664


def machine(path):
    data = open(path, "rb").read(4096)
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    return struct.unpack_from("<H", data, pe + 4)[0]


def main(folder):
    ok = True
    for dll, required in IMPLEMENTED.items():
        path = os.path.join(folder, f"{dll}.dll")
        if not os.path.exists(path):
            print(f"MISSING {path}")
            ok = False
            continue
        m = machine(path)
        names = {n for _, n in read_exports(path) if n}
        missing = [n for n in required if n not in names]
        print(f"{dll}.dll: machine=0x{m:04X} exports={len(names)} missing={missing or 'none'}")
        if m != AMD64 or missing:
            ok = False
    if not ok:
        sys.exit("proxy DLL check failed")


if __name__ == "__main__":
    main(sys.argv[1])
