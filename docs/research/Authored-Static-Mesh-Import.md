# Detached authored static mesh import

This is an editor-side asset authoring boundary. It does not allocate a native
catalog, create a game object, serialize MESHDATA41 metadata or write any game
archive. Original authored geometry and native GPU stream coding are independently
testable while the native model-loading and scene ownership contracts are resolved.

## Static GLB input

AuthoredStaticMeshImporter reads a bounded self-contained GLB 2.0 from a supplied
byte array, preflights the exact envelope and JSON before invoking the existing
SharpGLTF 1.0.7 strict reader, then maps its finite triangle geometry, hierarchy,
local matrices, indices, normals, tangents, UV sets, optional colors and authored
material references into Deviant's GeometryAsset. The source SHA and exact JSON
are retained, including harmless additive metadata. It never refers to game paths
or loads external buffers/images. One scene; bounded counts, JSON, input and
memory; no unsupported skin/morph/animation, required extensions, external
resources, invalid indices, cyclic/unplaced nodes or nonfinite/singular transforms.
This first geometry-only profile explicitly does not import textured materials
or native collision. Authored GLB coordinates stay metre/Y-up, right-handed;
no Detroit-native coordinate conversion is inferred.

## Detached native GPU stream coding

DetachedAuthoredGpuEncoder constructs the known 16-byte-aligned index and vertex
stream layout with unsigned 16-bit local indices, float3 positions, packed
signed-10-bit normal/tangent vectors, UNORM colors and binary16 UVs (up to four
sets, using the observed paired formats). Exact descriptor words and offsets are
returned. The existing independent NativeMeshGeometryDecoder decodes the
reconstructed bytes against a **synthetic in-memory descriptor only**. It must
match every position/index exactly, preserve attribute presence, and meet the
defined quantization bounds before the result is published. Multiple primitive
buffers and all four UV sets have independent fixture controls. Duplicate keys,
stale/unqualified shape, malformed indices, overflowed UVs, bad attributes,
cancellation and memory limits are refused. Source coordinates are recorded
separately; bounds candidates remain detached and cluster metadata is not exported.

There is still no native object or native asset file: OBB/cluster/bounds,
material allocation, complete MESHDATA41 serialization, native resource
container/sidecars, coordinates, and runtime registration remain unqualified.

## Independent original FBX roundtrip

Tools: Blender 5.3.1 separate background process, factory startup, disable-autoexec,
no stock files. The fixture generator creates all geometry itself, exports FBX
binary version 7400, cold-imports it in Blender, compares all original
world-space vertices independently, and exports a sealed GLB. The same product
importer validates the two actual GLB bytes and compares every placed vertex to
the original FBX fixture receipt in glTF basis (x,z,-y) with 0.0002m tolerance.
A second independent native GPU decoder reconstructs the imported mesh.

| Original FBX | FBX bytes | GLB bytes | vertices after split / triangles | Native-layout GPU bytes |
| --- | ---: | ---: | ---: | ---: |
| One metre cube | 11,836 | 1,756 | 24 / 12 | 560 |
| Asymmetric wedge, parent/rotation/non-uniform scale | 12,668 | 1,620 | 18 / 8 | 336 |

Cube: 8 original world vertices exactly represented; zero normal/UV quantization
error. Wedge: 6 original world vertices represented; maximum normal component
error 0.000807822. All positions and indices reconstructed exactly from the
detached GPU bytes. GLB SHA-256 respectively
4681b4ad0a7d10ff83defa1c573d21c9ab72270a8110394f479d7de194cbd5bd and
7acaa2285c5a7969b661d0040ab4f774038383966cde1c5cb4fc2ac869cc8caa.
The fixture Blender script is source only; no authored asset copy needs to
be shipped or game archive changed. All synthetic material regression checks
also pass and the asset budget drains on every tested success/refusal.

Reproduce: run tools/Deviant.MaterialExportPlanChecks/verify_authored_fbx_blender.py
under Blender --background --factory-startup --disable-autoexec --python-exit-code
2 --python <script> -- <new private output directory>. Then run
Deviant.MaterialExportPlanChecks --authored-glb <generated GLB>, for both files.
This is an independently tested FBX authoring conversion through Blender, not
a generic untrusted-FBX parser or in-game object placement.


## Actual stock rigid bounds qualification

Read-only pinned retail containers 33237 (broom) and 129545 (container)
yielded two native MESHDATA41 frames dc-object/21/2130/197880 and
dc-object/21/2130/207342, three groups and six parts, 9,411 decoded
vertices. Their GPU data is 136,864 and 127,904 bytes. The source
native layouts use distinct UV stream 0, float3 position stream 1,
and packed normal/tangent stream 2 (position descriptor 00020001).
The detached authored encoder's single-stream variant is decoder-verified,
not a claim about native material/shader stream binding.

On every stock group and part, the 15 stored OBB floats qualify as
center XYZ, three orthonormal axis vectors, and three half extents.
Projecting every decoded local vertex into those axes verified all nine
bounds; maximum outward error 4.77e-7. The group's extra four floats
are a candidate bounding sphere center/radius: all three radii match
the actual farthest vertex to float precision. Every part has the exact
extra sentinel (0,0,0,-float.MaxValue). Both frames have CLUPSKME flag
zero and all BLSHAPES group entry counts zero, proving that those
optional sections can be absent in these actual rigid sources.

AuthoredNativeMeshBounds now constructs conservative identity-axis OBB
candidates and a group sphere from actual authored local positions,
rounding extents/radius outward, and the exact observed part sentinel.
DetachedAuthoredGpuEncoder includes these candidates instead of zero
placeholders. The group contains encoded local geometry, not a claimed
world-space authored node composition. No minimum-volume native OBB
algorithm or runtime culling behavior is claimed. These fields have
not been serialized into the native game metadata.

Still unresolved: the stock per-part vector arrays have 2/4/10 entries
of 48 bytes, with some magnitude lanes changing by powers of 4 while
other lanes stay identical. Their semantics, native StoredWord and
material-binding/metadata serialization remain unqualified; no dummy
zero substitution is used. Reproduce the bounded real source check with
Deviant.MaterialExportPlanChecks --pinned-mesh-layout <local BigFile_PC.idx>.

## Observed split-stream rigid replacement (2027-01-02)

A bounded type-29 census inspected 482 of 1,538 small candidate containers,
found 148 mesh documents and twelve qualifying one-group/one-part rigid
meshes with no vectors, clusters or blend shapes. Eight have exactly 24
vertices and 36 indices. All twelve use descriptors 00020001, 010D0002,
04050000. The optional observed split encoder matches UV/position/normal
stream strides 4/12/4 and native cube offsets 80/176/464/560; the default
interleaved encoder remains unchanged.

Two independent real source fixtures (catalog 1619 and 137158) accept the
original Blender-authored cube in a detached complete 348-byte MESHDATA41
payload and rebuilt GPU SEGS package. Only the two verified 76-byte bounds
fields change in metadata. Original material references, unknown words and
original source hashes remain intact. The source GPU packages shrink from
200 and 204 bytes respectively to 193 bytes. The independent native reader
reconstructs authored positions, indices, normals and UVs, and both new
bounds verify. The proposed frame header updates the stored GPU length,
not its offset; outer container relocation, dependency records, and live
rendering are not yet qualified. No retail file or live object is changed.

Reproduce with --find-simple-mesh <local BigFile_PC.idx> and
--pinned-rigid-replacement <local BigFile_PC.idx> <authored cube.glb>.

## Detached complete type-29 resource

Both stock resources place the mesh GPU package at raw-suffix offset 0 and
its associated original texture package at offset 208. Their zero padding
is 8 and 4 bytes respectively, exactly the observed 16-byte alignment.
The replacement GPU package is 193 bytes and the same 208-byte aligned
texture boundary remains valid. The native DC_DATA logical extent and
indexed alternative size are therefore unchanged. The new writer rebuilds
only affected outer SEGS compression, retains unchanged compressed chunks,
checks the complete directory and nested mesh/texture decodes, and rejects
nonzero padding, stale source digests, and alternative-size disagreement.
The original stock texture package remains byte-for-byte identical.

Actual detached complete resources: 1619 (30,201 to 30,343 bytes; alternate
19,422), and 137158 (43,711 to 43,789 bytes; alternate 20,097). Both reopen
through independent SEGS/DC_INFO/DC_DATA/mesh readers, with all other frames
unchanged. Five stale/opaque/invalid cases per source are refused. These
are complete candidate resource payloads in memory, not an installed mod or
a claim of dependency resolution, rendering, or native loader compatibility.

## Catalog membership and detached index preview

Exact COM_CONT v6 and DEP references both uniquely resolve catalog 1618
(ID 161) to container 1619 (ID 323), and catalog 137157 (ID 440) to
container 137158 (ID 932). The complete five- and twelve-entry DEP pair
multisets independently match their DC_INFO directories, although stored
order differs. Opaque DEP words are not assigned a meaning or modified.

The exact catalog-reference searches reuse existing structural readers;
`--find-scene-catalog-ids` queries stored ENTCATLG entities and
`--find-catalog-declarations` queries typed mesh/character declarations.
Among 67 scene-section candidates, 66 qualified sections and 250 stored
instances had no catalog 161/440 matches. Among 1,156 registry groups,
1,153 qualified groups retained 41,742 objects. Catalog 161 has eleven
explicit authored empty/gameplay/sound-group declarations; 440 has zero
qualified matches. Incomplete source coverage cannot prove absence.

The same census found an exact menu-related candidate: the stored
`MENU Magazine` group (ordinal 301) has `FakeCharacter`, GUID
4291683470078215260, with native mesh catalog 241. There are twelve
qualified declarations of this catalog elsewhere (including this one).
Catalog ordinal 39058/241 uniquely points through both COM_CONT and DEP
to type-29 container 39059/483, with seven exact native directory pairs.
Its 24-vertex cube is 2130/194069, and its stock material is 2133/5749.
The independent native geometry and full detached container tests pass:
62,900 -> 63,233 bytes, GPU 198 -> 193 bytes, unchanged original texture,
unchanged alternative size 51,489. The menu magazine group has three
qualified script factories but no qualified factory for FakeCharacter;
this does not establish visibility in Chloe's camera or live spawning.

The separate SEGS_TYPE29 append preview checks the original PC v18 index,
all volume stamps, bounded exact source hash, unchanged alternative size,
SEGS header/table framing and exact dependency sidecar receipts. The
original index is untouched; each of three proposed in-memory indexes
reopens the exact selected row with only offset/length changed. Candidate
1619 would cross the signed 32-bit boundary of its existing volume;
137158 and 39059 do not. Runtime offsets and opaque dependency-sidecar
semantics are still unqualified. No archive is physically modified.

## Portable original-author geometry recipe

`DMSHRCP1` is a bounded versioned manifest and a self-contained authored
GLB, not a repacked retail container. It includes exact index fingerprint,
owner catalog/typed container/native mesh IDs, source catalog/dependency/
container/mesh/GPU digests, alternative size and authored GLB digest.
Unknown additive JSON is retained; duplicate/missing required properties,
wrong shape/version, truncated/trailing bytes and digest mismatches fail.
The hashes detect stale/corrupt bytes, not authorship or permission.

Creation independently reopens the exact local archive and validates
COM_CONT and DEP ownership, complete native pair correspondence, the original
source extent and authored split stream before emitting any package. Replay
rebuilds all native bytes from the installed source, not embedded materials
or stock geometry. The real menu-linked catalog 241 recipe is 2,594 bytes
(1,756 original-authored GLB bytes), SHA-256
514a36658f08a68c0f7b1167ae9840ff0483aeec7e8f7b7278857c3df917c0b9.
A cold independent process reconstructed the complete 63,233-byte resource
with SHA-256 0ca0c7b34db6064fd736b77edf53fbd06c0067dfe286317fcf1bcf658b0997f4.
The portable recipe contains no original game asset payloads or local paths.
No native loading, collision, coordinate conversion or rendering is claimed.

Test command: --pinned-rigid-replacement <local BigFile_PC.idx>
<authored cube.glb> [new recipe path outside game folder]. Cold replay:
--replay-rigid-recipe <local BigFile_PC.idx> <recipe.dmsh>.

## Standalone local archive and real viewport proof

`NativeRigidArchivePreview` reconstructs an exact, bounded one-reference
COM_CONT v6 / LOADCONT v2 catalog and its complete type-29 native resource
from the portable authored recipe and verified local stock source. The
new PC v18 index preserves the source header/version/opaque fields, uses
exact source type/flags/native IDs/alternative sizes, and two projected
rows (catalog offset 0, container offset 2,048 in package 0). Its DEP has
exact original owner extents and all opaque reference words untouched.
The independently reopened local fixture uses 161 index bytes, 65,281 data
bytes and 220 dependency bytes; both top-level catalog references resolve
uniquely and all seven native directory pairs match. A real catalog with
additional external resources is refused rather than silently dropping them.

The detached fixture reopens in the ordinary model browser: one 24-vertex,
12-triangle mesh, one fully prepared surface material and zero model issues.
The stock material has constant linear color 0.214041 in RGB, no stored
opacity/cutoff graph, program mode 1 and blend/draw selector 0; its unsupported
normal graph is still reported. On the RTX 4080, the actual unshown viewport
rendered two camera angles, with 112,625 foreground pixels compared against
an empty control and 113,398 changed pixels between angles. Repeated first
angle and restored drawing were byte-exact. The 512x512 PNGs are unaltered
B8G8R8A8 hardware framebuffer readbacks with display alpha made opaque.

The small archive is a local structural fixture, not a distributable mod.
It retains existing retail IDs, including seven globally unique nested
resource keys, so registering it beside the retail archive is unqualified.
Only the original-authored .dmsh recipe may be distributed. The stored DEP
opaque words, runtime duplicate-key policy, native placement and collision
remain unresolved. Retail files and game process were not modified.

Commands: --preview-rigid-archive <retail index> <recipe> <new local folder>;
--check-rigid-archive <retail index> <recipe> <preview.idx>; and
Deviant.SceneMaterialChecks --detached-rigid-render <preview.idx> <output>.

### Version-bound loader evidence

DetroitSDK (MIT, commit a206b9d) identifies GAME_MANAGER AddBigFile and
RemoveBigFile on the retail executable. The exact installed SHA-256 was
ECF52321921387E683904E089082D76B973326FC093AF14E524056715519C1CF.
Read-only instruction inspection confirms the Add handler passes a
string-like context value to its archive service, returns no Lua values,
and the called native implementation constructs .idx/.dbg/.dep/.dat
names from a stem. It invokes the matching remove path first, then creates
and registers an archive object. Retail .dbg is absent. This is evidence
for separate archive registration, not a qualified callable ABI, success
receipt, thread/ownership contract or general asset binding API. The
same-ID fixture must not be installed or registered without further
qualification of duplicate-key behavior and lifecycle.

## Namespace allocation evidence, not allocation

The PC v18 DEP walker now reports complete typed index/DEP maxima without
allocating native IDs. On the actual archive all 373,748 index rows and
1,002,543 references qualified. First values above observed maxima:

| Type | Top-level rows | DEP refs | Max observed ID | Unobserved candidate |
|---:|---:|---:|---:|---:|
| 3 | 2,649 | 8,091 | 3,585 | 3,586 |
| 29 | 3,265 | 3,265 | 7,637 | 7,638 |
| 2002 | 0 | 135,752 | 528,436 | 528,437 |
| 2009 | 0 | 61,002 | 327,611 | 327,612 |
| 2064 | 0 | 8,971 | 17,075 | 17,076 |
| 2130 | 0 | 23,548 | 229,785 | 229,786 |
| 2133 | 0 | 32,916 | 93,070 | 93,071 |
| 2193 | 0 | 2,624 | 3,537 | 3,538 |

Each candidate was independently checked absent in the exact index and
DEP. This does not establish engine limits, namespace allocation, free IDs
in another build, or safe registration. An independent raw DEP audit found
741,571 distinct type/ID keys, 741,652 distinct opaque word2 values, zero
word2 values shared by different typed keys, 112 repeated key occurrences
with differing word2 values, and all word3 values zero. Word2 max was
34,266,994. This makes reusing opaque word2 across newly assigned keys
unqualified; the engine semantics must be recovered, not guessed.

The menu-linked cube source contains two NODEs, TRANSFOR, MESH v29,
MESHDATA v41, SHADCUST, and an FX_EVNT v3 named ACC_EMPTYPROP. A raw
contiguous typed-pair census identifies eight links among the seven
objects, including node parent/child, entity references and mesh/material
links. These are only observed pairs; embedded Lua and shader data remain
opaque. No ID-remapped archive is emitted yet.

## Editor workflow

The model inspector now offers a Mesh tab for a compatible single static
native mesh (one 24-vertex/36-index part in a bounded type-29 container).
Choose an authored GLB, including an FBX converted locally to GLB. Source
catalog, member and all exact fingerprints are derived from the current
selection, not hardcoded. The full native resource is independently
reopened before the recipe is accepted. Preview validated mesh opens a
separate model-local viewer with exact reconstructed geometry and the
retained original material; the active source model is unchanged. It is
explicitly a detached preview, not an installed resource. Save exports a
new portable .dmsh only outside the game folder; existing targets are never
overwritten. A failed/cancelled new import preserves the previous valid
draft; unload cancels and drains pending work.

Actual menu-linked source was selected through the normal model view, the
new tab became available, the original FBX-converted GLB produced the exact
2,594-byte recipe, and preview used the changed geometry with the verified
stock material. Both themes at 280/540px passed layout/capture, action and
picker cancellation, invalid import preservation, existing-file and game
folder refusal, and unloading. The broader navigation regression passed.
This narrow first editor workflow does not yet accept arbitrary topology,
new native identity allocation, direct FBX decoding or live insertion.

### Direct FBX authoring adapter

The Mesh tab now accepts FBX as well as GLB. FBX uses an explicitly chosen,
trusted locally installed Blender executable, not an embedded executable,
network service or direct proprietary-format guess. Conversion runs in a
separate bounded background process with factory startup, automatic scripts
disabled, image search disabled, a private temporary directory and isolated
configuration. It exports selected static mesh/parent-empty geometry into
sealed GLB, without authored material/image export; the native recipe
retains the exact stock material. The same independent GLB and native
resource checks apply. No existing game or Blender session is disturbed.

Actual Blender 5.3.1 conversion of both original-authored FBX fixtures
reproduced their original GLBs byte-for-byte: 11,836 -> 1,756 bytes for
24-vertex/12-triangle cube, 12,668 -> 1,620 bytes for the 18-vertex/8-triangle
asymmetric parented wedge. Source FBX digests remained unchanged. Malformed
FBX and cancellation failed safely. Both dark/light UI paths directly chose
the original FBX, then saved the exact same 2,594-byte menu-cube recipe as
GLB import. The wedge remains outside the currently qualified native
replacement shape, not silently coerced into a cube. Direct FBX does not
imply arbitrary-topology native serialization or runtime registration.

### Resized rigid geometry and portable recipe v2

The detached writer now has an explicitly separate variable-topology path.
It accepts the same independently validated original rigid cube profile, one
authored static part using the observed split position/normal/UV0 layout,
and one bounded canonical GPU SEGS segment. It writes the two geometry
count fields (24 and 33) and two part count fields (67 and 79), both bounds,
and independently verified wrapper sizes. The original opaque mesh control
word, palette, cluster and blend-shape metadata are not invented. The
two-GPU-package container adjusts the 16-byte-aligned texture start and
DC_DATA body/alternative sizes, while retaining exactly the stock texture
bytes and unrelated native objects. An original fixed-shape recipe remains
byte-for-byte replayable; DMSHRCP2/version 2 stores the same source receipt
and authored GLB only and selects the resized path. It is not an installed
resource or a collision-free mod.

Two original Blender FBX fixtures (hexagonal prism 36 vertices/20 triangles;
tapered column 72 vertices/44 triangles) passed across native containers
1619 and 39059. The menu-linked local fixture moved the texture start from
208 to 336 or 640 and the alternative size from 51,489 to 51,617 or 51,921
respectively. Both cold detached archives resolve the exact same seven
native dependencies, and the normal model loader supplies one mesh and one
complete material with no loader issues. Real RTX 4080 viewport capture
shows both from two camera angles, with stable exact repeat/restore and
nonempty empty-control differences. Both direct FBX imports pass normal
Mesh inspector tests in light/dark themes. Source data and previous
2,594-byte v1 recipe remain unchanged. None of these tests executes Detroit.

### Typed local reference preflight

NativeReferenceRemapAudit consumes an exact bounded native directory with
verified byte preimages. It takes precise reference extents from COM_CONT,
ENTITY, NODE, MESH, MESHDATA, SHADCUST and FX_EVNT readers, resolving each by
the full local type/ID pair. MESHDATA byte-range capture is opt-in, so
ordinary model loads retain their previous parsing behavior. A separate
bytewise scan reports only opaque local-key matches, never elevating them
to typed writable fields. Missing and duplicate local keys are distinct,
and no result can authorize remapping or invent DEP allocation words.

Actual container results:

| Ordinal | Frames | Typed local reference sites | Opaque local matches |
| --- | ---: | ---: | ---: |
| 39059 (menu-related) | 7 | 8 | 0 |
| 1619 | 5 | 3 | 0 |
| 137158 | 12 | 11 | 4 |

All 22 typed sites have unique local targets. The four opaque matches in
137158 are three pairs in type 2173/23 at byte offsets 44700, 44708 and
44716 (target FILETEXT IDs 28549, 28517 and 36468), and one ACDB type
2177/115 pair at 381 (target 2173/23). Zero opaque matches is not proof of
complete reference coverage: shader program, Lua, implicit identities and
unqualified subclass fields remain. Synthetic ambiguity/missing/null and
opaque-only cases, changed byte preimages, omitted directory frames,
cancellation, and all existing material tests passed. No native files
were written. The global DEP Word2/engine lifetime policy is still unknown.


### Detached local node placement

A bounded type-29 rewriter now serializes a translation into the exact
reversed-matrix local NODE v5 field. It checks source and node fingerprints,
requires a complete finite affine hierarchy and qualified selected node
flags/pivot/attachment profile, changes only the three stored local
translation components, preserves the raw GPU suffix and other native
bytes, and independently reopens the rebuilt container. The computed
world-space translation is checked for the selected node and descendants;
unrelated nodes retain their transforms. The separately stored world
matrix remains unchanged: the actual menu scene has both identity and
nonidentity stored world matrices even for nonidentity authored local poses.
Its runtime cache semantics are not established, so this is a detached
placement proof rather than a live mutation.

Five actual root/leaf tests in containers 1619, 39059 and 137158 passed
with inverse translation restoring exact decoded metadata and GPU bytes.
Three nonidentity leaves in the actual menu section 137178 (IDs 467727,
467729 and camera node 467794) independently reopened the complete 16-node
hierarchy with only the selected composed pose changed. An independent
rotated-parent synthetic case verifies parent-basis translation and
preserves unrelated parent and stored-world matrices. No-op, nonfinite,
out-of-range, stale and cancelled operations are refused.

The local two-row structural preview also accepts a selected NODE
translation after verifying the authored mesh recipe and exact source.
A variable 36-vertex prism recipe combined with root delta (1,2,3)
preserved its changed GPU buffers and moved both hierarchy nodes with the
same seven native identities. The rebuilt original-ID container digest is
8ffb38b4027bd69c5c8266cc0b1d7ca9fd8094bb4f145b76092a04b180374f94.
This is still a local detached archive proof; no collision-free registration,
retail file change or actual game load has occurred.


### Portable mesh placement editor (v3)

The selected mesh's exact MESH entity LOD reference and unique NODE are
resolved in its small native catalog. The complete NODE hierarchy supplies
a finite composed catalog-local transform and conservative transformed
bounds. This is intentionally distinguished from live scene visibility or
placement. The normal model loader can project the prepared material and
geometry to the decoded NODE transform without pretending to have a live
scene instance.

The Mesh editor now accepts local X/Y/Z offset values and has explicit
Apply/Reset actions. A successful change creates DMSHRCP3 (version 3),
retaining the original underlying mesh recipe version, exact native
entity-linked NODE fingerprint and absolute local offset. Replay
independently reconstructs the original authored geometry and applies the
qualified local translation. Zero resets exactly to prior v1/v2 bytes;
editing the offset is absolute, not cumulative. Existing unfamiliar
top-level and nested placement fields survive an edit. Invalid input,
foreign/stale NODE receipt, duplicate override or cancellation does not
overwrite a prior valid draft. No stock data is added to the portable
recipe. Existing v1/v2 byte-exact receipts and fixed-preview behavior
remain unchanged.

Actual tests used the original cube, prism and tapered column. The
respective v3 recipes are 2,814, 3,322 and 4,642 bytes; reset restored each
original wire byte-for-byte. Both resized meshes were rebuilt into
separate, locally stored native archive fixtures with the source mesh's
actual NODE 15005 translated by (0.4, 0.3, 0.2), then cold reopened by the
normal archive/dependency/model readers. Native bytes and index/DEP
receipts remained consistent, with all seven native references and
original GPU geometry preserved. Actual fixed-camera RTX 4080 viewport
foreground centroids shifted from (257.075, 258.357) to (307.812, 224.760)
for the prism, and (255.325, 299.286) to (297.498, 274.928) for the column.
Repeat frames and collapsed/restore controls were exact; no blank or
off-screen result. The normal UI test independently validates the
imported geometry, new NODE placement, exported recipe, invalid-input
retention, reset and unload at 280/540px in both themes. These are
detached editor tests, not in-game loading.

The same Mesh editor file picker reopens a matching existing .dmsh, verifies the exact selected catalog/member and local replay before replacing the active draft, restores its saved offset, and preserves every original wire byte on re-save. The actual placed prism roundtrip and deliberately corrupted recipe rejection passed both themes; reset restores the original mesh-only recipe.

### Qualified larger original static geometry

The variable (v2) recipe path now admits original single-part rigid
MESHDATA41 sources with the observed exact 348-byte metadata profile,
one index/vertex buffer, 16-bit triangle indices and split streams
4/12/4/0, a canonical single compressed GPU segment, and bounded decoded
extent. The four original count fields and both frame length fields must
agree with the independently decoded source bytes. Only the observed
opaque control values 393536/393537/393539 are admitted and retained
verbatim; their runtime meaning is not inferred. Unknown controls,
multisegment original GPU and multiple GPU mesh/material package layouts
still fail. Legacy v1 remains limited to its original 24/36 profile.

A second source with 220 vertices/720 indices (catalog 28214, native
194092) and a third with 560 vertices/2970 indices (catalog 39254, native
194093) each accepted the original-authored prism and tapered column
topologies; an authored cube with either larger original uses v2.
The four exact candidate roundtrips preserve the original material
package byte-for-byte. Both local two-row archive fixtures cold reopened
with all nine native DEP entries, a complete material and no loader
issues. The RTX 4080 viewport captured 85,175 and 51,384 foreground
pixels respectively with stable repeat/empty/restore, plus a distinct
second angle. Both sources also passed the full model-view Mesh tab
workflow at 280/540px, in both themes, including placement, save/reopen,
cancellation/invalid-input retention and zero reset. The previous
byte-exact cube receipts and full material regression suite still pass.

Actual source profiles with a multisegment 76,416-byte GPU (234130) and
multiple mesh/material packages (111405) remain refused. The source
editor panel presents candidates based on the bounded rigid geometry
shape; full native and dependency proof occurs before a recipe is
accepted. This is still detached local preview, not live game mod loading.

### Two-segment original GPU sources

The variable receipt path additionally validates the observed canonical
two-segment nested source package. Its original decoded-size cap is now
128 KiB, while authored output remains the existing bounded single
segment (up to 64 KiB). The exact expected original total is derived from
the original index and vertex counts, not a claimed package length.
Every original compressed chunk must occur in ordinal order, start at
the preceding compressed end rounded to 16 bytes, use the compressed
tag, and independently decode to exactly 64 KiB except the final tail.
All table/inter-chunk padding must be zero. No suffix or unqualified
extra bytes are allowed. The rebuilt one-segment header is synthesized
from canonical fields; the old two-entry table is not copied.

Actual source 234130/227767: 2,920 vertices, 9,006 indices, 76,416 decoded
bytes, stored GPU 38,549 bytes. The two chunks are 32,584 and 5,925 stored
bytes, with decoded sizes 65,536 and 10,880 and exactly eight zero bytes
between chunks. The original control 393539 stays unchanged. The
authored prism and column candidates cold reopened in ordinary model
loading with all 13 dependencies, one complete material and no loader
issues. Native output SHA-256 respectively
714cf6cea79550c88c4346b96a9920597e1cf360728628f469de7f07db44a65d and
b3937e16a524fa135138a3db732dd2c23d3974afd0ffbd0b75e88c354d5a81aa.
Actual RTX 4080 captures had 85,175 and 51,384 foreground pixels and
92,625 / 56,794 in another orientation. Original single-segment recipes
retain exact byte receipts; modified header, chunk descriptor, nonzero
inter-chunk padding and unknown mesh controls are rejected despite
recomputed digest. Multiple GPU packages in one native container remain
unsupported. Unchanged auxiliary native objects (including any
collision/animation data) are not converted by the geometry writer.
The preview is not evidence of a loadable live game mod.

### Multiple native mesh and material GPU packages

Variable recipes now accept a bounded, completely described GPU
inventory in a native DC_DATA v23 container. Every 52-byte wrapper
must have exact matching stored/decoded lengths and a unique identity;
its physical start is independently checked against the previous
package end aligned to 16 bytes. Unsupported wrappers, overlaps,
nonzero padding, unowned suffix bytes, mismatched repeated decoded
lengths, truncated nested SEGS and missing material bindings are
rejected. The selected mesh is rebuilt; unchanged packages retain their
raw bytes and every metadata/header field except the required relative
GPU offset. The outer body length and alternative size are updated.
V1 retains its fixed two-package layout and prior exact output.

Actual native container 111405 (catalog 111404): two mesh GPU packages
and two material packages, at original offsets 0, 224, 448 and 53568.
Selecting either mesh independently rebuilt its geometry while
preserving the other three GPU byte sequences exactly. In the first
mesh (189577), the independently decoded opaque StoredWord/TailFlag2
pair 1232348160/1 differs from the usual 2139095039/0; the variable
path accepts that observed pair unchanged and rejects a mismatched
pair even with a correct recomputed digest. The second mesh (194742)
uses the usual pair. Both original 24/36 cube inputs now derive
version-2 receipts in this multiple-package container.

The actual prism and column candidates cold reopened all 16 native
dependencies with one complete selected material and no loader issues.
Exact native SHA-256 values:
9391f4094dff80b4b46f9cfa276ba060db87ff629ae805f4ab1a5c96e79fbd50
and 01b8df94692157c0aa6fdf414e38870149118c0a00f53c1c6133934caa1971b6.
Actual RTX frames had 85,175 / 51,384 foreground pixels and
91,853 / 55,761 on another angle, with stable repeat/empty/restore.
Both actual selected NODEs have flags 268435465 and a nonzero
pivot (0, 0.49851313, 0); the local translation writer correctly refuses
their unqualified pivot semantics. The editor retains geometry import,
preview, save and reopen despite an attempted rejected placement; the
previous draft remains byte-for-byte unchanged. No unsupported physics,
pivot movement or other runtime behavior is inferred.
