# Detached texture overlay preflight

A DTXOVL01 envelope now has a second verification boundary: independently obtain the selected native material binding from the current archive, then reconstruct the detached edit from its original FILETEXT, catalog, ETF and mip. Compare the fresh owner receipt, installation-specific source revision, original and edited ETF hashes, decoded mip hashes, dimensions, and color space. Revalidate the source after replay. A supplied-memory replay is explicitly not an archive proof. Neither successful path establishes global exclusivity, game-load compatibility, or permission to overwrite the original file.

The v1 replay deliberately supports the same narrow single BGRA8, unconverted, literal-range format as the current project texture editor. Unknown/additive envelope fields remain transport-preserved. Tests cover linear and sRGB replay, forged original and edited hashes, stale binding and stamp, changed payload bytes, cancellation, budget and exact original preservation. The actual retail BC4 ten-mip source at catalog ordinal 229453 was freshly re-read and correctly refused; a stale stamp was rejected before any archive reads.

## Actual archive source discovery

Install index SHA `e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4` (PC v18). The opt-in bounded prefix scan of type-29 containers inspected 608/608 up to 128 KiB and 930/930 from 128 to 512 KiB. The respective 889 and 5,956 native texture frames yielded 26 and 259 raw-format hints; only two passed the strict single-mip prefix filters, both in container ordinal 81036. Larger containers remain unscanned. These hints were independently verified through the native texture reader and catalog 81035 (`COM_CONT` SHA `e5a06e3b7f29408374992739f8a43eca7fd8caa90c2b208ae3ed2ee24731cdef`).

| Native member | ETF archive ordinal | Dimensions | Stored bytes | Segments |
|---|---:|---|---:|---|
| dc-object/19/2137/251059 | 81174 | 256×256 sRGB BGRA8 | 20,577 | 4 compressed, 0 literal |
| dc-object/57/2137/268809 | 81177 | 2048×2048 linear BGRA8 | 3,599,726 | 256 compressed, 0 literal |

Both decoded complete single mip images with exact retained FILETEXT and ETF hashes. The bounded primitive-use census did not find a model slot for either member, so neither is yet an admissible `MaterialSlotReceipt` target. They may have another owner type; do not infer absence of use. Six independently examined tiny changes in the 256×256 texture all failed the existing exact-encoded-length zlib parameter search. The original payload digest was unchanged. This is an actual limitation, not a claim that textures cannot be edited.

The next encoder work should establish a variable-length detached ETF/SEGS reconstruction, including explicit length/offset fields, retained gap semantics, and native readback. That will require a new versioned editing path and index append/relocation proof, not silently loosening the current v1 overlay contract. Runtime loading and the scene-graph/texture owner remain independent verification steps.

Commands (only an explicitly selected local installation): `Deviant.MaterialExportPlanChecks --find-overlay-origins <index>`, `--find-overlay-origins-medium <index>`, `--pinned-overlay-origins <index>` and `--pinned-local <index>`. These do not publish or write native game data.