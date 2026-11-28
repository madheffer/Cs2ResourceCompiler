"""vtex_mip0.py <a.vtex_c> <b.vtex_c>: decodes the top level of two DXT1 textures (mips stored smallest first,
lz4-compressed where COMPRESSED_MIP_SIZE says) and prints the 4x4 blocks whose decoded pixels differ."""
import struct
import sys

import lz4.block


def blocks(b):
    off, count = struct.unpack_from("<II", b, 8)
    out = {}
    end = 0
    for i in range(count):
        p = 8 + off + i * 12
        o, s = struct.unpack_from("<II", b, p + 4)
        out[b[p:p + 4].decode()] = (p + 4 + o, s)
        end = max(end, p + 4 + o + s)
    return out, end


def top(path):
    b = open(path, "rb").read()
    bl, end = blocks(b)
    d, _ = bl["DATA"]
    w, h, depth, fmt, mips = struct.unpack_from("<HHHBB", b, d + 20)
    eo, ec = struct.unpack_from("<II", b, d + 32)
    ep = d + 32 + eo
    sizes = None
    for i in range(ec):
        t, o, s = struct.unpack_from("<III", b, ep + i * 12)
        if t == 4:
            start = ep + i * 12 + 4 + o
            sizes = list(struct.unpack_from("<%dI" % mips, b, start + 12)) if s > 12 else None
    assert fmt == 1, fmt
    raw_sizes = [max(1, (w >> m) // 4) * max(1, (h >> m) // 4) * 8 for m in range(mips)]
    pos = end
    data = {}
    for m in reversed(range(mips)):
        raw = raw_sizes[m]
        stored = sizes[m] if sizes else raw
        chunk = b[pos:pos + stored]
        pos += stored
        data[m] = chunk if stored == raw else lz4.block.decompress(chunk, uncompressed_size=raw)
    return w, h, data[0]


def decode(w, h, blob):
    px = {}
    bw = w // 4
    for by in range(h // 4):
        for bx in range(bw):
            k = (by * bw + bx) * 8
            c0, c1, idx = struct.unpack_from("<HHI", blob, k)
            px[(bx, by)] = (c0, c1, idx)
    return px


wa, ha, a = top(sys.argv[1])
wb, hb, b = top(sys.argv[2])
pa, pb = decode(wa, ha, a), decode(wb, hb, b)
bad = sorted(k for k in pa if pa[k] != pb[k])
print(f"{wa}x{ha}: {len(bad)} of {len(pa)} blocks differ")
rows = {}
for bx, by in bad:
    rows.setdefault(by, []).append(bx)
for by in sorted(rows):
    print(f"  block row {by} (y {by * 4}..{by * 4 + 3}): x blocks {rows[by]}")
