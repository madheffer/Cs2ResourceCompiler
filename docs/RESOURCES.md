# Single resources

The resource compiler side (the `s2c compile`, `texture`, `sheet`, `svg` and
`sound` commands): what each type needs, and how it compares with
`resourcecompiler.exe`. Map containers are in [CONTAINERS.md](CONTAINERS.md).

## Parity with resourcecompiler

The contract is decoded-tree identity, not byte identity. LZ4 is
encoder-defined, so matching Valve's bytes would need their encoder build.
The engine reads the decoded tree plus the container metadata, and those are
what the tests pin (`Source2ContainerAuthorTests` against the compiles in
`tests/Source2.Compiler.Tests/RcReference/`).

| type | container | RED2 | RERL | DATA tree |
|---|---|---|---|---|
| `.vsndevts` | matches | matches | n/a | identical |
| `.vdata` | matches | matches | matches | identical |
| `.vpcf` | matches | matches | superset (G3) | differs (G2) |
| `.vsurf` | matches | matches | n/a | identical (RC_PARITY C10 on main, ledger 260) |
| `.vcompmat` | matches | matches | n/a | identical; texture inputs refused (ledger 261) |
| `.vtex`, `.vsnd`, `.vsvg` | authored | authored | n/a | binary |
| `.vagrp` | no ground truth (extinct in CS2) | | | |

Rules:
- **KV3** is binary v5. A block is compressed when its payload is above
  about 256 bytes and stored raw below (tier0 `binary_auto`, CONTAINERS.md).
- **Integers** narrow by value: 0 and 1 as singletons, then Int32.
- **Shared passes** (ledger 262, `Kv3References`): `resource:` and `resource_name:` strings are fixed up
  (lower case, forward slashes), `resource_name:` strings become RED2 weak references, `soundevent:` strings
  soundevent subasset references, and RERL and the weak list are sorted by `V_stricmp_fast`.
- **What the installed RC compiles** comes from `game/bin/assettypes_common.txt` (`m_CompilerIdentifier`). `.vsmart`
  is listed with none; `.vpulse`, `.vmix`, `.vdsp`, `.vrr` and the animation graph types are only in Valve's unshipped
  `assettypes_internal.txt`, so the user's RC cannot compile them. Left of the listed ones: `.vpost` (bakes a colour
  correction volume), `.vsndstck`, `.vrmap`, `econitem`, Panorama `.vcss` / `.vxml` / `.vpdi`, and `.vmdl`.
- **References** are stated twice, as a `resource:`-flagged string in DATA
  and as a RERL entry with `Source2ResourceId.ForPath` (MurmurHash64B, seed
  0xEDABCDEF). Checked on 90,371 references of 116 maps and all of pak01
  (`ResourceRefIntegrityTests`).

Open:
- **G2:** RC migrates a `vpcf26` source to the current particle schema, and
  we do not. Whether CS2 still honours a legacy-GUID particle needs an
  in-game check.
- **G3:** RC drops a renderer-material reference it cannot resolve; we list
  every flagged reference.

After a CS2 update, run `tools/rc-oracle.ps1`. It recompiles the
`RcReference` probes. When a fingerprint drifts, update
`Source2ContainerAuthor.SpecByExtension` and the fixtures.

## No donor file

A template only ever contributed the 16-bit resource version (patched
settable, `third_party/patches/vrf-resource-version-settable`). The header is:
```
u32 fileSize; u16 headerVersion 12; u16 Version; u32 blockInfoOffset 8; u32 blockCount;
{ fourCC, u32 offset, u32 size } x blockCount; 16-aligned payloads
```

Per type:

| type | version | blocks | RED2 special dependencies |
|---|---|---|---|
| `.vtex_c` | 1 | `RED2 DATA` | Texture Compiler Version fp 11; Texture Encode Quality fp 1 user 3 |
| `.vsvg_c` | 2 | `RED2 DATA` | Vector Graphic Version fp 2 |
| `.vmat_c` | 1 | `RERL RED2 DATA INSG` | Material Compiler Version fp 25 plus the texture ones |
| `.vsnd_c` | 4 or 5 | `RED2 DATA` | Sound Compiler Version fp 1 |

Notes:
- **Texture encoding semantics.** A texture's encoding (for example
  `Mip HemiOctAnisoRoughness` on packed normals) rides in RED2; with no
  template, state it in `TextureDef.EncodingSemantics`.
- **INSG** is the shader's vertex input signature. It follows the feature
  combo, not the shader name (22 signatures across 14 shaders in 600
  materials). So `MaterialAuthor.NewContainer` takes it as an argument, and
  `ExtractInputSignature` lifts one from a material.
- **Shader dependency.** A material's shader dependency fingerprint is only
  known from a real compile, so it is passed in.
- **METADATA.** Our textures write a `METADATA` extra-data entry that stock
  textures lack; nothing shows it matters.
- **In game:** authored textures, sheets and SVGs are confirmed. An authored
  `.vsnd_c` has not been played yet.

## Sprite sheets (`.mks`, the SHEET block)

> **A material's `.mks` is Valve's (2026-11-27, map ledger 419); `s2c sheet` is not yet.** A `.mks` named as a
> material texture compiles through `RcSheet` (src/Source2.Compiler/Texture/Rc/RcSheet.cs) inside the ordinary child
> texture compile, byte for byte with Valve's RC on cx_sheet, cx_sheet2 and cx_sheet3 (fixtures in
> RcReference/materials, both MaterialCompilerTests theories). The standalone `s2c sheet` command still builds the
> VRF-derived layout described under the format below (`MksSource`, RGBA8888, NO_LOD, one mip) and differs from Valve.
> The port, from the decompile (rc 0923):
>
> - `TextureSheet_ParseMks` 181e9f5e0: lines split on spaces; `loop` / `clamp`, `packmode rgba|flat`,
>   `sequence` / `sequence-rgba <n>` (numbers in order), `frame <image> <time>`; the sequence name is `"%d"` of its
>   number. Everything else is refused by RcSheet (see below).
> - `Texture_GenerateSheetData` 1801335f0: the frame images as FloatBitMap's linear load gives them (v * (1/255f) for a
>   width that is a multiple of 4, else v / 255f), then the best packing 181e8f210 (width from 4096 down to 64, least
>   power-of-two area, ties the squarer, shrunk to the smallest halving that fits) and the pack 181e906d0 / 181e908d0 /
>   181e8f880: each size rounded up to the pad 4 << 2 (16, set by the parser), a shelf packer, the used extents rounded
>   to powers of two, padding repeating the last row and column (the copy 181e8f620).
> - The atlas is the child's input image: SrgbToLinear on red, green and blue (180c3bc80, not an image load's gamma
>   table), the child's format (DXT1 here), and 181e8f590 raises the minimum mip size to max(4, min(W, H) >> 2) so no
>   stored level has a side under it; the reflectivity still comes from the whole chain.
> - The SHEET extra block (type 2) follows the fallback bits; writer 181e91330: offset 8 (0 with no sequences) and the
>   count, 32-byte headers (running index, clamp = no loop, frames, total time with a clamped sequence's last frame of
>   several at time 0, name), per frame its time and image, UVs `(pos + 0.5) / size` to `(pos + size - 1 + 0.5) / size`.
> - RED2 (child and material): the frame images as input dependencies (no `.txt`) and the special dependency
>   "Texture Compiler Version GenerateSheetData" 5.
> - Refused (not measured): transparent edges (crop margins 181e988c0, overlaps 181e98630, bleed 181e99570), images
>   without an alpha channel, packmode rgb+a (181e90ad0), sequence-rgb / -a, alphacrop / noalphacrop, hcrop / vcrop,
>   clamp-extendlastframe, layout_owner, ga_frame, several images or swizzles in one frame, a sheet beside other inputs.

The animation lives in the texture: a `.vpcf` picks a sequence and a rate,
and SHEET holds the frames and UVs. SHEET version 8, with every offset
relative to its own field:
```
u32 version 8; u32 numSequences
sequence header (32 B): u32 id; u8 clamp, alphaCrop, noColor, noAlpha;
                        u32 framesOffset, numFrames; f32 totalTime; u32 nameOffset, floatParamsOffset, floatParamsCount
per sequence: name (padded to 4), frames (f32 displayTime, u32 imageOffset, imageCount),
              images (32 B: croppedMin, croppedMax, uncroppedMin, uncroppedMax)
```

- `totalTime` is the SUM of the display times, not a rate.
- UVs address texel centres: `(x + 0.5) / width` to
  `(x + w - 0.5) / width`.
- `s2c sheet` declares `GenerateSheetData` fp 5 and ships `NO_LOD` with one mip (Valve's material path does
  neither: see the note above).
- The `s2c sheet` `.mks` grammar follows VRF's emitter:
  - `packmode`;
  - `sequence`, `sequence-rgb` and `sequence-a`;
  - `LOOP`;
  - `frame <file> <time>`.

  `MksSource.Parse` rejects any line it does not know.
