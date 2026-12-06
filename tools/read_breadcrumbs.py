#!/usr/bin/env python3
"""Print the breadcrumb ring written by a Volterra proxy DLL.

Usage: python3 tools/read_breadcrumbs.py %LOCALAPPDATA%/GameFixer/logs/<game>/d3d12.breadcrumbs
Layout matches CrumbHeader/CrumbEntry in wrapper/common/gw.cpp.
"""
import struct
import sys

NAMES = {1: "ProcessAttach", 2: "ExportCall", 3: "DeviceCreated", 4: "DeviceRemoved",
         5: "DredEnabled", 6: "AdapterInfo", 7: "Note", 8: "CaughtFault", 9: "RuleApplied"}


def main(path):
    data = open(path, "rb").read()
    magic, esize, cap, freq, nxt, pid, module = struct.unpack_from("<8sIIqqI28s", data, 0)
    if magic != b"GWCRUMB1":
        sys.exit("not a breadcrumb file")
    module = module.split(b"\0")[0].decode()
    print(f"module={module} pid={pid} entries_written={nxt} capacity={cap}")
    first = max(0, nxt - cap)
    t0 = None
    for n in range(first, nxt):
        off = 64 + (n % cap) * esize
        qpc, tid, cid, a, b, text = struct.unpack_from("<qIIQQ32s", data, off)
        t0 = qpc if t0 is None else t0
        ms = (qpc - t0) * 1000.0 / freq if freq else 0
        print(f"{ms:10.3f} ms  tid={tid:<6} {NAMES.get(cid, cid):<14} a=0x{a:X} b=0x{b:X} "
              f"{text.split(b'\0')[0].decode(errors='replace')}")


if __name__ == "__main__":
    main(sys.argv[1])
