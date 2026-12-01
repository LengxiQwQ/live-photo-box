# Synthetic regression fixtures

`谷歌自己合成的.heic` is a deliberately synthetic, non-device regression fixture.
It is not part of the formal device corpus and must never be presented as a
Google, Apple, or other vendor sample.

- Provenance: existing local malformed-XMP regression fixture, copied unchanged
  into this versioned test-fixture location for P4 R5.
- Intended coverage: fail-closed handling when live-photo XMP properties and
  `Container:Directory` do not share one `rdf:Description` owner.
- SHA-256: `B75BD5CAD6E8036929E50C9617982C857C9D2D072686D4C156FAA9BAC82F47F6`
- Byte length: `6293579`

Tests verify this hash so fixture drift cannot silently alter the malformed
input they exercise.

## Short video timing fixtures (2026-11-03)

These are generated test patterns, not camera or device evidence. Test execution
uses the fixed files and the product Native encoder; it does not require FFmpeg.

| File | Bytes | SHA-256 | Independently checked schedule |
|---|---:|---|---|
| `vfr-silent-last-short.mp4` | 11290 | `B267AC6156E653BB268FC06E205F4271AD5A16B2732A0D00BAA492921A9BDFF6` | 8 frames at 0,.1,.2,.3,.6,.9,1.2,1.5 seconds; final duration .1 seconds; total 1.6 seconds |
| `bframes-silent-cfr.mp4` | 14290 | `F00813467BE53AF70E1B9A95EBE5FA298D23FAF8993CD1C1FBCC81042B7BEBAA` | 16 frames at 10fps; B frames exercise decoder drain; total 1.6 seconds |

Both use 128×96 `testsrc2`, AVC/yuv420p, explicit BT.709 CICP and colr, and no audio.
Offline generation used FFmpeg 9.0.2/libx264. VFR selected `lt(n,4)+not(mod(n,3))`
from a 10fps/1.6s input, with `-fps_mode vfr -bf 0 -use_editlist 0`; the B-frame
fixture used `-bf 2` and the normal complete-frame edit. Both set
`-x264-params colorprim=bt709:transfer=bt709:colormatrix=bt709 -movflags +write_colr`.

## 10-bit Main10 SDR HEIC fixture (2026-12-01)

Generated test pattern (not a real camera capture) used by high-bit-depth fail-closed
and same-container passthrough tests (`ImageColorHighBitDepthTests`, `P5FacadeRegressionTests`).
Test execution reads this fixed file directly and does not require FFmpeg at runtime.

| File | Bytes | SHA-256 | Independently verified facts |
|---|---:|---|---|
| `tenbit-main10-sdr.heic` | 1702 | `0E8EEBEA257AB86A54F9D539415DDB71D35D9DD8D1A8100645759FADF096BBAE` | ISO/IEC 23008-12 HEIF (`heic`/`mif1`), primary item #1 (`hvc1`), 64×64, HEVC Main 10 (`yuv420p10le`), `pixi=[10,10,10]`, no ICC/nclx/GainMap |
| `neutral-audio.mp4` | 22112 | `B3D471821A773E19358B1641CA8C6AB57879795F226344ECC40325B512DEAB1D` | 128×96 AVC/yuv420p BT.709 (16f @ 10fps, 1.6s) + AAC-LC 48kHz mono, clean `moov` without `udta` |
| `neutral-silent.mov` | 14204 | `3A30AFC35D43AE5607BDFED913A29236F6A0ADDADB9124184984B353925FD2D2` | 128×96 AVC/yuv420p BT.709 QuickTime MOV (`qt  `, 16f @ 10fps, 1.6s), clean `moov` without `udta` |
| `neutral.jpg` | 211 | `FB913C45A84127D20334D5C8D113DA3D8BCED92CED281587F187665F120EBF63` | 64×64 clean baseline JPEG with no EXIF/XMP/ICC/COM segments (for Native CTest target writer/validator suites) |
| `neutral.mp4` | 16147 | `1FD46E4BFF2BAF374351CCB06D32272A677E080A85EA5A13FD29C88506823F4D` | 128×96 AVC/yuv420p BT.709 (16f @ 10fps, 1.6s, `-bf 2 -g 8`, `stss=[1, 9]`), clean `moov` without `udta` |

Offline generation encoded a single 64×64 `testsrc2` frame with FFmpeg 9.0.2 / `libx265`
(`-profile:v main10 -pix_fmt yuv420p10le -x265-params crf=28:bframes=0:repeat-headers=0:info=0:colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited -tag:v hvc1`)
and packaged its exact `hvcC` and IDR sample payload into minimal `ftyp` + `meta`(`hdlr`/`pitm`/`iinf`/`iprp`(`hvcC`,`ispe`,`pixi`)/`iloc`) + `mdat` boxes.
Independently verified with `ffprobe 9.0.2`, `ffmpeg -f null -` (exit 0), `PyAV` (`hevc Main 10 64x64 yuv420p10le`), and `ExifTool 13.59`.
