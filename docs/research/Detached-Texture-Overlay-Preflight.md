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
## Variable-length detached encoding and index preview

The separate `DetachedResizedTextureWriter` supports canonical ETF_RAW_/SEGS v1 buffers with ascending 16-byte-aligned physical segments, zero alignment gaps and no suffix. It preserves the original decoded words, compression kinds, opaque ETF header fields and unchanged encoded streams. Each original compressed segment and new stream passes the strict single-zlib check. Only the selected changed streams are recompressed; length words, tagged offsets, SEGS compressed span and ETF payload length are recomputed and the entire result is independently decoded. Noncanonical ordering, overlong/nonzero gaps, opaque table padding, suffixes and compressed streams too large for the 16-bit field are refused. This is a separate path; existing literal/exact-length v1 overlay behavior is unchanged.

Actual 81174 passed a visible 64×64 checker edit. The 4,096 intended pixels span two compressed segments; the detached native ETF changed from 20,577 to 20,161 bytes, with candidate SHA `bc042e324154c8569b24f1159dc7c20f51d47aa1f7a656ae68124cd4def326ab` and decoded SHA `7e59221dda2764465a8dfa36e678a87ba6db3b3e27ceb1eeb5e5af25ea84b8d2`. The unchanged streams and original hash were verified. Actual 81177 has oversized gaps of 7,324, 1,977 and 7,886 bytes, including nonzero bytes, and correctly failed the conservative resized-encoding gate.

`ArchiveRelocator.AppendReplacement` now proves grow/shrink storage for fully verified small **detached** PC v18 archives, with unflagged raw ETF rows, no alternate size and no sidecars. Independent synthetic reopens verified 4,203→123 and 4,203→8,283-byte native compressed textures, exact index offset/size and unchanged old volume prefix. The current retail index is outside this write profile: all 373,748 entries have flag 1, and the dependency sidecar exists. The sidecar has 49,016 ETF_RAW_ rows with no outgoing entries, 81,502 incoming typed references and a consistent opaque three-word tuple per target. Each of the two verified texture payloads has one stored catalog-81035 dependency occurrence; that is not proof of runtime or exclusive ownership. The opaque field meaning remains unqualified.

The independent, **no-write** `ArchiveAppendPlanner.PreviewRawTextureAsync` verifies the selected index, volume stamp, original ETF extent/digest and sidecar digests using read-only pinned handles. It generates only a detached index plus replacement bytes; it never copies any full volume. All original index rows are preserved except the two selected offset/size fields. In actual row 81174 the proposed append starts at byte 2,122,848,256 of volume 6, with 16 bytes of alignment padding and 20,161 new bytes. The independently generated two-field difference matches a candidate index SHA `9789fc3f405f1ca2d283c6f641fb1be0853a20bc9ffdd6cb8f0865b37557b78d`; the original retail index and `.dep` SHA are unchanged. This is an in-memory preview, not a deployed archive or verified native loader. The next step must qualify the native flags, dependency use, actual archive-read interception/overlay, and runtime behavior without editing the stock files.
## Portable native-member rectangle delta (DTXDLT01)

A separate versioned package supplies an authored BGRA rectangle, not a stock
DDS, ETF, source mip, container, volume, or installation path. Its 44-byte
header precedes a length-limited JSON receipt plus the tightly packed authored
rectangle. Manifest and rectangle digests detect corruption, not authorization.
The source receipt binds the exact index content ID, catalog, native FILETEXT
member and typed payload ordinal/ID, reference table/metadata/payload hashes,
original mip and expected edited mip, dimensions, color space and rectangle.
Unknown additive JSON is retained; duplicate or missing required fields,
out-of-bounds/empty/no-op patches and stale hashes are refused.

Fresh replay estimates the source through the existing native texture session,
reserves from the shared asset memory budget, pins and rereads the exact local
source, independently decodes the original mip, constructs bounded per-row
range edits, and revalidates the source after reconstructing the candidate.
Source and candidate are independently decoded to verify exact original and
expected mip hashes; unchanged decoded allocation/padding and stored segments
are preserved by the canonical resized writer. The content receipt omits the
physical installation stamp; fresh local evidence is always required. A caller
supplying detached evidence receives no physical-archive verification claim.

Real PC v18 origin 81035/81036, native member dc-object/19/2137/251059:
a 64x64 authored checker requires **17,249 bytes total**, of which 16,384 are
authored BGRA pixels. The freshly reopened local data reconstructs a byte-exact
20,161-byte ETF candidate (original 20,577 bytes) and the exact edited mip
digest independently proved above. The original index, dependency file and
asset remain unchanged. The second actual texture's unexplained opaque gaps
remain unsupported. Both linear and sRGB synthetic cases verify an exact
one-pixel rectangle, unchanged bytes outside it, additive receipt preservation,
required-field, tamper, duplicate, stale, no-op, cancellation and budget refusal.

This is a portable editor artifact, not a native mod loader or a claim of
exclusive usage of the texture. It can be passed to the no-write append
planner separately; the live asset loading/dependency contract remains open.
