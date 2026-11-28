"""make_sheet_probe2.py <out dir>: a second .mks probe (map ledger 418): frames of sizes that are not multiples of
4 (the pad), six 30x30 frames that should pack in two rows, explicit clamp, lowercase loop, a single-frame clamped
sequence, and patterned pixels (so the block encoder sees real content). Opaque RGBA PNGs only: transparent
edges (crop) are refused by RcSheet."""
import os
import struct
import sys
import zlib

out = sys.argv[1]
os.makedirs(out, exist_ok=True)


def png(path, w, h, seed):
    rows = []
    for y in range(h):
        row = bytearray([0])
        for x in range(w):
            r = (x * 37 + seed * 53) & 0xff
            g = (y * 29 + seed * 17) & 0xff
            b = ((x ^ y) * 11 + seed * 71) & 0xff
            a = 128 + ((x + y + seed) % 128)
            row += bytes((r, g, b, a))
        rows.append(bytes(row))

    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)

    data = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) \
        + chunk(b"IDAT", zlib.compress(b"".join(rows))) + chunk(b"IEND", b"")
    open(os.path.join(out, path), "wb").write(data)


png("p2_a.png", 10, 6, 1)
png("p2_b.png", 13, 20, 2)
for i in range(6):
    png(f"p2_tile{i}.png", 30, 30, 10 + i)
lines = ["sequence 0", "loop", "frame p2_a.png 1", "frame p2_b.png 0.5",
         "sequence 1", "clamp"] + [f"frame p2_tile{i}.png {i + 1}" for i in range(6)] + \
        ["sequence 2", "frame p2_b.png 2"]
open(os.path.join(out, "s2csheet2.mks"), "w", newline="\n").write("\n".join(lines) + "\n")
open(os.path.join(out, "s2csheet2.vmat"), "w", newline="\n").write(
    '// THIS FILE IS AUTO-GENERATED\n\nLayer0\n{\n\tshader "csgo_unlitgeneric.vfx"\n\n'
    '\tTextureColor "materials/s2csheet/s2csheet2.mks"\n}\n')
print("wrote", out)
