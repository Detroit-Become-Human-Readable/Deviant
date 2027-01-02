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
separately; fabricated bounds/cluster metadata are not exported.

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
