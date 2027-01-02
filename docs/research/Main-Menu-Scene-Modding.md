# Main-menu scene modding: stored evidence and runtime acceptance

The initial acceptance case is a harmless visible prop in the Chloe menu,
with the character and menu behavior unchanged. A native prop isolates scene
registration and lifetime from custom-mesh conversion. A custom authored mesh
is a separate second milestone. No game or save modification has been attempted
by these tools.

## Supported retail build and external research

The installed Steam retail executable SHA-256 is
`ECF52321921387E683904E089082D76B973326FC093AF14E524056715519C1CF`.
It matches the retail build listed by
[BZIUKK/DetroitSDK](https://github.com/BZIUKK/DetroitSDK/tree/a206b9d6d8d5bfb03be98c909c301e26137386b5)
at the pinned revision. Its MIT [license](https://github.com/BZIUKK/DetroitSDK/blob/a206b9d6d8d5bfb03be98c909c301e26137386b5/LICENSE)
was checked directly. Third-party portions retain their own notices.
No SDK code or binary is included in this change. The SDK describes a
version-gated single-player Lua host with scene events, frame/unload callbacks
and a camera query surface. Its
[recovered method table](https://github.com/BZIUKK/DetroitSDK/blob/a206b9d6d8d5bfb03be98c909c301e26137386b5/docs/com-instance-methods.md)
lists object-instance creation and scene-graph add/remove methods, but the
entries do not establish a callable receiver, parameter ABI, return ownership
or safe release sequence. The particle-emitter Spawn methods are not generic
mesh instance creation. Do not call these entries on name/address evidence.

## Exact installed archive observations

Index SHA-256 `e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4`.

- Authored GameObject registry: 1,153 of 1,156 groups qualified, 41,742
  declarations, 67 candidate scene roots. Search is explicitly incomplete;
  name matches are declarations, not runtime objects.
- MENU group ordinal 300: the authored Chloe object has GUID
  5082626218708112551 and character catalog 1462. Its parent is the MENU
  declaration GUID 4877423232076103185. The group names camera locators for
  main, close-up, options and profile; these have not been matched to a
  live camera transform.
- MENU group ordinal 648: AREA MENU GUID 9162631772504386887, mesh catalog
  3096, resolves by the existing qualified catalog/dependency association
  to native scene container ordinal 137178. Gallery also refers to this
  catalog; don't infer menu-only ownership.
- Independently decoding ordinal 137178 yielded 39 objects, 16 nodes, four
  root nodes, one native CAMERA entity (ID 338, NODE ID 467794), one catalog
  instance and zero scene diagnostics. That instance is MENU_GAME_INSIDE,
  catalog 3095, index ordinal 137179. The camera node has an available
  composed transform, but the separately stored world matrix is identity;
  the runtime selected camera and coordinate convention need positive proof.
- Static instance search checked 66 of 67 exact DEP roots, 189,346,329
  stored bytes; the omitted ordinal 75233 exceeds the configured per-source
  cap. MENU_GAME_INSIDE occurs exactly once in the qualified scope, in the
  menu section. No Chloe/dummy/cube or box/crate/prop label is found among
  its 250 qualified static catalog instances.
- The authored registry includes a logical CubeBlocker and an Objet dummy,
  neither with standalone mesh catalog evidence. Eden Club has exact
  cardboard-box child paths but the child path is not a standalone catalog
  or a runtime load proof. Model selection still needs a qualified
  renderable catalog/mesh and lifetime, not a guessed object name.

## Reproduce read-only

`Deviant.SceneGameObjectRegistryProbe --find-declarations <BigFile_PC.idx> MENU CHLOE DUMMY CUBE`
uses the existing source-pinned registry and returns bounded authored
name/path matches with incomplete scope. The synthetic registry suite checks
case-insensitive matching, exact path ownership, explicit group-name search,
truncation and cancellation.

`Deviant.SceneProbe --find-scene-instances <BigFile_PC.idx> MENU_GAME_INSIDE`
returns the independently decoded static catalog instance, exact node and
typed catalog candidates. It has a total stored-byte cap, per-container
stored and decoded caps, bounded output and source-stamp checks.
`Deviant.SceneProbe section <BigFile_PC.idx> 137178` and
`... structure <BigFile_PC.idx> 137178` independently verify native scene
and node evidence.

## Live acceptance, not yet implemented

Use the exact locally owned retail build and a separately reviewed loader
candidate. First observe scene lifecycle and camera, then qualify one native
renderable prop, its creation/interface/deletion contract and scene owner.
Only then test a single reversible placement under the exact menu scene
lifetime. Demonstrate baseline, visible prop, and removal/unload across a
return to menu with recorded actual viewport evidence. Do not write the
retail archive, alter Chloe or hide cleanup failure. A subsequent custom mesh
test must independently prove the conversion and asset-load route.

### Detached SDK and script-call census

The pinned SDK offline anchor verifier passed 108 anchors (102 unique signatures, zero failures). The installed native broom fallback (catalog ordinal 33236, model 33237, clip 33627) independently resolves to five nodes, three mesh primitives and 5,468 vertices; the stored 334-frame clip changes three world geometry hashes and returns finite transforms. This is stored mesh evidence, not a runtime spawn.

The SDK's method-table scanner found 3,427 methods in 394 registrars; 329 registrars have a mapped class. The two unattributed `CreateObjectInstance`/`CreateObjectInstanceEx` registrars also register object activation, destruction, mapping and registration methods. The separate `AddToSceneGraph`/`RemoveFromSceneGraph` registrar contains only those two methods. Static native inspection confirms separate creation handlers and a paired scene-graph operation, but not a supported scripting receiver, full parameter marshalling, ownership or cleanup contract.

A bounded read-only scan of all 855 type-63 script bundles (185,052,925 bytes) found zero exact NUL-terminated occurrences of the four creation/scene-graph names. Positive controls found 13 `GetCameraDirector` and 472 `SceneStart` occurrences. All scanned outer tags were SBCHK. This is a negative result only for the checked script bundles, not proof that the engine cannot instantiate models or that no other script format calls them.

The opt-in diagnostic in `tools/Deviant.DetroitSdkProbe` uses the documented menu label and the SDK's identity gate; it is not loaded automatically. The detached SDK candidate built with MSVC and passed its full 872 offline test checks after the three documented portability changes. A first Steam process exited with an access violation before any SDK log appeared, despite the launcher returning a module handle; therefore runtime bootstrap was not established. The unmodified control subsequently exited normally. The game window could not be inspected due to an approval timeout. Both test processes were closed and executable, DXGI helper and index hashes remained identical; no stock files were modified. The next live test requires a visibly stable menu before attaching the bounded diagnostic.

### Exact engine creator registration and lifecycle sequence

The exact pinned retail executable contains one Lua 5.1 float/32-bit-size chunk, at file offset `0x1D97190`, root `@luna.lua`, length 13,528 bytes, SHA-256 `d0d75d2b46644de36981acc60f5862315a48aef47ab8369a04597ec25b536be6`. It parses into 24 prototypes using the pinned SDK's offline reader; no chunk is executed or distributed. Root prototype 20 (lines 330–337) resolves a Lua template and passes an existing `game_object` and context to the Lua helper; prototype 12 records that object and root controller in the new table. These Lua table factories do not themselves allocate a native game object.

Root prototype 6 (lines 113–155) supplies the native destruction contract used by shipped Lua. At PCs 59–61 it resolves the empty-named component of `QDScript.GAME_ENGINE_SERVICE`. PCs 62–76 then call that receiver with the existing event-owned object, in order: `DeactivateObject`, `UnregisterObject`, `DestroyObject` (three arguments through CppCall, no returned values used). The object was obtained from the event instance's game-object key and the calls are conditional on its destruction flag. This establishes an authored cleanup route, not authorization to delete arbitrary objects or to reuse handles across scene transitions.

The pinned SDK's `docs/script-model.md` identifies registrar `0x140490A10` as the main game-engine service. Independent disassembly of the exact retail image corroborates the registration descriptions and parameter descriptors rather than inferring them from the handler names:

| Registered method | Registration site | Observed parameter names, in order |
|---|---|---|
| `CreateObjectInstance` | `0x140490D24` | `object` (game object to instantiate), `sContext` (new instance context) |
| `CreateObjectInstanceEx` | `0x140490E4B` | `object`, `sContext`, `parent` (parent game object) |

The `object` and `parent` descriptors use the same native game-object type registration helper; the context uses the string registration path. Both creator registrations also attach a `Hidden` property. The other recovered creator registrar at `0x1404A4900` explicitly marks its methods deprecated in favor of this service. Separately, the `AddToSceneGraph`/`RemoveFromSceneGraph` descriptions at `0x1408EDD50`/`0x1408EDD6D` describe a **locator**, not a generic model or game-object spawn operation. Do not call those as a mesh-instantiation shortcut.

This narrows the next live experiment to the existing engine-service creator and exact authored template/context, but the new instance return shape, ownership transfer, registration/activation requirements, menu template validity, and native model-loading contract still need independent evidence. No creator or destruction method has been invoked by Deviant; no new live attempt was made after the prior window approval timeout.
### Native creation status versus script-instance lookup

The exact registered creator pointers are thunks 0x14045D610 and
0x14045D620, which jump to 0x140487860 and 0x140487A90. Both native
implementations call common creator 0x140463A00. Each tests the temporary
resolved object, sets a byte success status (0x1404879BC and 0x140487BA8),
then releases the temporary handle; the first explicitly returns the
zero-extended byte at 0x140487A6C. This is evidence of a boolean-style native
status, **not a returned instance object**. The scripting marshaller still
needs independent qualification. Do not pass the status value to a cleanup
method.

The embedded Luna prototype 12 writes its native game-object argument into a
script instance table, records the native root controller, and indexes the
table by context. Prototype 13 retrieves the context entry, while prototype
21 exposes the (template UUID, context) lookup and returns nil when the
template is absent. Prototype 15 removes the context's Lua entry and clears
its native object association; it does not invoke native destruction.
Prototype 1 generates or retrieves an object's context string through the
engine's variable services. It is not a read-only allocation probe: when
missing it may create/increment variables. Therefore no speculative use of
this helper with active menu objects.

All 855 stored type-63 SBCHK script collections (185,052,925 bytes) were
read a second time with exact NUL-terminated controls. Observations:
87,358 references to the template lookup across 855 collections; 9,128 to
the template-instance factory across 855; 31,131 to the context helper
across 692; 216 to GetObjectFromComInstance across 36. No exact
Retrieve, RetrieveByName, GetDbTypeFromName, GetDbIdFromTypeAndName or
CreateObjectInstance call strings were found in these collections.
SceneStart positive control again yielded 472 references.
These are exact stored strings, not an execution count.

Pinned sample script collections 1307, 1308, 22042, 43577 and 137238
independently confirm that the generated template factory receives a native
game-object argument and context, while separate event callbacks look up
the template UUID/context. In collection 22042, chunk offset 0x2B90, a game
script at line 28 retrieves an existing component from a variable container,
passes it to GAME_ENGINE_SERVICE.GetObjectFromComInstance, and stores the
returned value as a game-object variable. This qualifies a native reverse
lookup *for an already known component*, not a lookup of arbitrary model
catalogs. The path from a new native creator invocation to the corresponding
new component or Lua context remains to be established. The authored Broom
label search has seven hits but no standalone model/character-catalog
associations; it is not yet an eligible template merely because its mesh
can be decoded.

No runtime call, object creation, game modification or native model load was
performed by this investigation.

### Exact authored template pair discovery (generalized)

The existing complete QD property reader and typed GC_SCRIPT_CONTEXT
role/reference parser now feed SceneScriptTemplateReader. This reads exact
group and script-collection sources from a pinned archive, and follows the
stored role 0x0150D6D2 or 0x0BBC95D2, resource type 63 and native ID plus
64-bit chunk key. Each qualified pair matches the full authored owner GUID
and context in both chunk source tags. The creation-side Lua prototype
must contain the observed generated factory prefix with the native object
and context passed in the correct order; the retirement-side chunk must
independently clear the same UUID. Duplicate, missing, foreign, unmatched
and unsupported role evidence is never promoted to a pair. The retirement
chunk's Lua table cleanup is **not** native DestroyObject.

Actual main-menu group 300 (native ID 5112), collection resource 368582
(type 63, native ID 232) yielded 34 paired script templates with no
diagnostics and ten unassigned script slots. Main root and Chloe:

| Authored owner | Factory key | Retirement key | Script template UUID |
|---|---|---|---|
| MENU 43B016967F223E11 | 7BD9AB93C6B02840 | D7EBAE7E7F6CD70A | b063fad2-b33d-40c4-8d91-ac04c5a6f0c1 |
| Chloe 46891D9DF42F14A7 | F36A822A4D623992 | D7CAF6E1EA6E57F2 | 9996405b-7dba-406c-afb5-74db28236178 |

Native GC_SCRIPT_CONTEXT component full GUIDs are 8220730027270691848
(MENU) and 17161245766522732088 (Chloe). The factory and retirement
chunks are exact authored references, not fuzzy label matches. Other
chapters contain other Chloe-named script tags, and are not substituted.
The stored owner context is empty; this is not a current runtime object
context or an assertion that either is active.

The same implementation was verified on six positive groups and one
negative group: MENU (34), Game (1), The Painter/Carl House (11),
Fun Fair Gameplay (1), Fun Fair chapter (10), Fun Fair intro (14), and
Fun Fair Cyclo declaration group 516 (zero paired, two unassigned).
Across these seven groups **71 pairs**, no parse diagnostics, no
associations invented for unassigned slots, all observed leases drain.
Command: Deviant.SceneGameObjectRegistryProbe --script-templates
<local BigFile_PC.idx> <groupOrdinal>. The synthetic matcher covers foreign
owner, malformed argument, duplicate factory, non-nil retirement,
harmless extra instructions and cancellation; the existing 116 registry
checks and 434 flowchart evidence checks also pass.

This enables a real authored script-instance catalog suitable for a future
read-only menu baseline and generalized object inspector. The handoff from
a native creation result to a newly owned live instance is still unproven.

The pinned stored script collections also supply the read-only native
holder call contract: 2 exact IsObjectRegistered strings (2 collections),
15 IsObjectActivated (6); the MENU holder name appears 157 times (13),
Chloe holder four times (only collection 368582). The script at collection
329361, chunk 0x25, nested prototype (0,45), calls the service with a
known holder and consumes the returned registration status; collection
81503 chunk 0x218E, nested (0,30), confirms activation in the same
receiver/argument shape. The actual MENU chunk at offset 0x25 contains
the Chloe holder with the exact authored GUID and uses GetCI; this
diagnostic does not copy the subsequent shipped mutating call.

A separate optional menu_objects.lua diagnostic has passed actual Lua
5.1 host tests for both holders, stable generation/rate, registration
before activation, missing handle, wrong type, native error, global cap
and unload. It is not in the detached first-stage candidate and has not
been run in Detroit. Actual live gate remains the stable stock menu and
successful camera/lifecycle baseline first.

### Exact native DEP reader and one consuming path

The pinned retail executable's version-18 archive startup path
0x140528D90 opens the dependency stream (call at 0x140528E4B) and
invokes the dependency parser 0x14052AA30 at 0x140528E6D. The parser
reads an outer type-group count, then type and group count, and loops
over that group's IDs. Its entry constructor at 0x14052ADE0 reads the
reference count, then five 32-bit words per reference at
0x14052AE6B/AE7C/AE8D/AE9E/AEAF. It copies all 20 bytes into its
array (16-byte copy at 0x14052AEFA/AEFF plus final word at
0x14052AF03/AF07). This establishes native grouping and record
width, not new ID allocation. On the exact installed PC v18 source,
all 373,748 groups contain just one ID and the three leading owner
words match the index rows; the existing one-owner-per-row parser is
qualified for that observed shape only.

The lookup at 0x14052B120 copies 20 bytes per reference into a
caller-owned array. The archive lookup at 0x14053CD30 first searches
the selected archive's type/ID, then can search other archives in
reverse list order. One consumer at 0x140588A70 obtains that list
(call 0x140588B27) and iterates 20-byte records. Its loop explicitly
loads only words 0 and 1 (0x140588B80/B83), calls 0x140588120 and
0x14053FC80 with that pair, and advances by 20 (0x140588BB9).
No access to words 2 through 4 occurs in that specific loop. This
does **not** prove the words unused by every other path, nor prove
asset lookup precedence or a safe allocation/registration ABI.

The local read-only verifier
tools/Deviant.DetroitSdkProbe/verify_dependency_contract.py checks
the exact EXE/IDX/DEP source digests and 28 independent decoded
instruction anchors using local capstone/pefile. It also independently
walks all 1,002,543 references. There are 117,586 nonempty owner
lists; 82,069 are strictly ascending by opaque word 2, but not all.
There are no duplicated typed pairs or word-2 values within an owner
list. Globally, 741,652 distinct word-2 values map to one
(type, ID, word 4) tuple each; 741,571 distinct typed keys have
112 references with a different word-2/word-4 variant than their
first observed tuple. All word-3 values are zero. This excludes
simple index ordinal, file offset and list-position interpretations;
it does not establish what opaque word 2 or 4 means or how to assign
a new value. Do not invent either. The verifier does not execute
game code or modify files.

### Actual menu and larger-container reference coverage

The native remap audit now reuses the independently qualified
ENTCATLG v2, LIGHTABC, IBLLIGHT v13 and SCN_GLBL v17 field readers
in addition to the previously supported NODE, ENTITY, MESHDATA,
MESH and FX_EVNT families. It validates every exact field extent
against its raw preimage; a qualified unbound texture sentinel stays
unbound. In the actual 39-frame menu section 137178, all six earlier
opaque local pair matches now have exact typed source fields:
ENTCATLG catalog 3/3095, projection-light texture 2137/238345,
three IBL textures and SCN_GLBL camera 2007/338. The audit reports
70 typed sites, 69 unique local and one external COM_CONT 29/6742
(not resolved by the local directory). Zero remaining raw local-key
matches is not a claim that all native fields are understood.

A bounded 20-owner dependency-backed sample independently checked
14 PHYBATCH v10 records (type 2140, one class, 33 bytes, observed
initial byte 0) and seven DECALPRO v4 records (type 2219, exact
ENTITY superclass and 17-byte subclass body). The former has two
exact pair windows at payload offsets 17 and 25, types 2201 and
2018; the latter has a pair at the subclass body start, type 2232.
Their other bytes remain opaque. Wrong class version or target
type is refused. Actual 234130 and 111405 now each have 23 typed
unique-local sites and no remaining raw local-pair matches.
28215 and 39255 each have 13 typed unique-local sites and no raw
matches. The older 137158 source still has four opaque matches
in auxiliary shader/action records. Synthetic qualified versus
wrong-version scene-global and physics records distinguish typed
sites from opaque matches. All audits retain CanRemap=false:
no fresh IDs, global runtime objects, stock asset writes or
in-game creation have been qualified by the research.

### Native archive registration and removal semantics (exact retail build)

The version-pinned wrapper audit now verifies another 50 instruction
anchors and four literal suffix references in the installed executable.
Both GameManager AddBigFile and RemoveBigFile wrappers discard their
operation's result and return zero (0x1407C964C / 0x1407C97BC). A
zero result is not a successful load receipt.

The AddBigFile core at 0x140696F90 first invokes the same name-based
removal routine. It then constructs the .idx, .dbg, .dep and .dat paths
by appending exact four-byte suffixes. It allocates a 0x230-byte
archive, constructs it, registers a separate 0xA8-byte record with role
3, then calls the native archive loader. The record is appended to the
manager's list at +0x178 (encoded count at +0x180). The loader can
return failure, but the add core immediately sets record byte +0x90
and calls the subsequent enumeration without checking that result.
Thus neither wrapper result nor this byte alone proves sound loading.

The removal routine builds the same suffixed name, searches the list
for the first equal name length/bytes, without a role check in that
search. It invokes a resource-cleanup pass before closing and
destroying the record. In that cleanup pass 0x14053D650, the code
enumerates archive entries and obtains a class and typed ID before
calling 0x140589480 and 0x140578750; we have not established that these
operations exclusively affect objects owned by the requested archive.
The subsequent record erasure matches pointer identity. The dependency
fallback in 0x14053CD30 searches the same list in reverse order after
the selected archive, but this is only one dependency lookup, not
proof of general resource collision precedence.

These observations change the runtime acceptance requirements:
a non-colliding, exact archive identity; verified inputs before
registration; positive observation of loaded records/resources rather
than wrapper success; and independently established cleanup ownership.
An original-ID detached preview cannot be treated as a disposable
in-game overlay. No invalid archive registration or removal was
executed. The read-only verifier now reports 78 instruction anchors,
four literal suffixes and the earlier full dependency corpus census.

### Multiple mesh edits in one detached project

The new NativeRigidMeshProject portable DMSHPRJ1 envelope stores
only exact authored child .dmsh files and their checksums. Each child
retains its original wire bytes (including optional manifest fields).
The bounded profile permits two to sixteen distinct version-2
mesh-only recipes for the same exact catalog, container, index and
dependency fingerprint. Project output is capped at 64 MiB.
Placed v3 recipes are not silently reduced to mesh-only edits.

CreateVerifiedAsync validates every original receipt independently
before composing any candidate. The detached archive builder applies
the sorted distinct edits in memory; each rewrite checks all
unselected native metadata and raw GPU package bytes. No intermediate
archive is published. The batch retains catalog and dependency
identity, so it can be opened in Deviant as a separate local
structural preview but remains ineligible for retail registration.

On the exact installed original container 111405, two previously
independent replacements (mesh 189577, authored prism, 36 vertices
and 20 triangles; mesh 194742, authored column, 72 vertices and 44
triangles) now coexist in the same detached archive. The complete
candidate is order-independent and portable-replay-identical. The
other two GPU packages are byte-identical; all unrelated native
payloads and headers are unchanged apart from relocated GPU offsets.
The cold normal model loader loads both meshes and two complete
materials with zero issues. The two-row index and 16-member native
dependency inventory resolve on cold read. Candidate container SHA
ac9d0e50a0238c3ef29c5ebb0c3be7bf8e2fd987b90b664f3cbe1a6ee9a232f1.
Duplicate mesh, different original container, digest-correct stale
receipt, truncated/tampered envelope, and cancellation all fail
without a published candidate. The full material suite and new
synthetic portable-project validation checks pass. This is a
combined offline archive and portable project API, not a new
in-game loader or a desktop project editor yet.

The same cold combined archive was also rendered using the actual
Deviant native-material GPU viewport on an RTX 4080. Two draw nodes
gave 55,003 and 45,492 isolated foreground pixels respectively;
the combined 512px image had 60,236 foreground pixels, 66,630
changed pixels at the second angle, exact repeat and restored draw,
zero retained CPU budget. The existing single-mesh and authored
placement render tests still pass. Both meshes are shown in their
model-local preview; this establishes rendering, not scene placement.

The desktop Mesh tab now has a collapsed Multiple mesh replacements
section. It combines saved recipes, opens an existing project,
previews all meshes together in the normal model viewer, and saves
the portable .dmproj without overwriting an existing file. It leaves
the single-mesh draft independent, retains the previous valid
project on cancellation or failure, and cleans only its own three
small scratch archive files after preview. The preview is explicitly
model-local and never installed. Actual two-recipe button workflows
passed in both themes at widths 280 and 540; cold native materials
and geometry are complete, the saved project is byte-exact on
reopen, and the scratch directory and model budget are released.
The original single mesh selection/import/preview/save/reopen
and unsupported-pivot regressions still pass.

### Pivot-bearing NODE translation, exact native serializer evidence

The local read-only verifier verify_node_transform_contract.py pins
the retail EXE and checks 71 decoded instruction anchors, both
16-float reverse matrix serialization orders and seven SIMD constants.
At 0x14022DC10 the native reader loads flags to +0x120, three
pivot floats to +0x100/+0x104/+0x108, the raw local matrix to
+0x40 and the stored world matrix to +0x80. It reads a parent
reference and attachment index, then clears bit 1 (mask
0xFFFFFFFD) on load. The corresponding writer at 0x14022DDA0
uses the same field order. Matrix read/write at
0x1405F4B30 / 0x1405F4CC0 both run from +0x3C down to +0x00,
confirming serialized raw XYZ at the reversed local matrix words.

Native world access at 0x14013A4A0 calls recompute 0x14022B320
when bit 1 is clear. The latter tests bit 0, reads the pivot and
calls 0x14022AFE0 only when set. Its SIMD routine preserves
the basis and computes the position correction from pivot and
basis-row norms independently of the raw translation. It adds
the original position and pivot after the normalized transformed
negative pivot, preserving W; this matches the existing
SceneTransformMath position correction, up to floating-point
rounding. Then the code composes parent (different route for a
nonnegative attachment index), caches world at +0x80 and sets bit 1.
The native local-position script wrapper also updates only xyz
at +0x70 and clears bit 1 recursively. This offline evidence
supports translation, not arbitrary pivot edits, rotation,
attachment transforms or native resource ownership.

The detached writer now adds the requested delta to the RAW
serialized matrix translation rather than to the pivot-adjusted
position. It preserves the entire pivot, flag word, stored world
cache, GPU bytes and every other native payload. Independent
reparse must recover the exact corrected local matrix, then a
matching parent-basis world delta. Supported flags remain bounded
to 8/9/268435464/268435465, finite values, and no parent attachment.
A nonzero pivot with bit 0 disabled is valid and left untouched.
Unknown flags, nonfinite/degenerate matrices and attachments
remain refused. The independent synthetic fixture uses a rotated
nonuniform basis with nontrivial pivot correction and a rotated
parent. Zero-pivot legacy wire and replay hashes stay unchanged.

Actual read-only sample: 384/384 evenly sampled bounded native
containers, 6,610 NODEs, 586 nonzero pivots. 484 flag 268435465
and 101 flag 268435464 records had attachment -1; one enabled
pivot had attachment 0. None in this sample exhibited a
nontrivial pivot position correction above 0.0001 source unit;
do not claim an actual rotated nontrivial pivot observation.
Six actual nodes in four containers (2361/355676,
2644/286444, 3207/369023, 3207/381909, 3207/381910,
3433/420306) successfully translated in detached memory,
including both active and inactive pivot profiles. Container
2126/275182 was correctly refused by the existing SEGS bound.

Both real authored meshes in 111405 now support the previously
refused local placement. Actual NODE 235529 and 235528 retained
pivot (0, .49851313, 0) and exact untouched state. Portable v3
cold replay yields catalog-local (.4, .30000004, .2) and zero
offset restores the original byte-exact v2 recipe. Candidate
SHA-256 1a11e7f8197d0d9adce0f5c80bcfecacf4dfb00d2e19bc45d72abf1f168bcafd
and c46d34d96b4154a9d35ffc2440a137ce2315e5606820f4562d602918398e17be.
Actual RTX4080 viewport with fixed camera verifies both moved:
prism pixel centroid (257.075,258.357) to (307.812,224.760);
column (255.325,299.286) to (297.498,274.928).
Both real WPF editor workflows passed in light/dark and
280/540px layouts, including persisted offset, preview, save,
reopen, zero reset, cancellation and preservation on invalid
input. This is catalog-local detached behavior only. It does not
establish a live newly loaded object in Chloe's menu.

### Native loaded-object lookup versus archive fallback

The exact-build verifier now also checks 44 native resource
lookup anchors. One real dependency request path at 0x14058828F
first calls 0x14053CE50, which resolves the class and looks up
the complete resource ID in its loaded-object table. A hit
returns without consulting the archive list. Only a miss
calls 0x14053CEA0, passing no preferred archive. The fallback
walks the manager list +0x178 from last to first and stops at
the first typed ID match (per-archive lookup 0x140529E60).
When supplied a nonnull archive record, it skips any other
record instead. Its result includes the selected archive
record at output +0x10. This establishes one ordinary lookup
path, not a guarantee all callers use the same policy.

Per-archive lookup rejects zero and signed-negative IDs before
searching the complete type/ID in low-byte buckets. Full retail
IDX/DEP census confirms all 373748 top-level IDs and 1002543
dependency IDs are positive signed 32-bit, with largest ID
528436 in the observed data. The class object table hashes
the ID with its high bit cleared for bucket selection, but
compares the full original ID at record +8 and walks the
linked chain +0x18. One insertion helper at 0x140589670
prepends a record without its own duplicate check; callers
could still enforce uniqueness. No ownership, free-ID allocator,
or safe overwrite of already-loaded objects is inferred.

Therefore a detached preview with original retail keys cannot
be registered as a safe test merely because its archive is later
in the list. The already-loaded class objects may win, and
archive-removal cleanup can resolve class-global IDs. Fresh
collision-free identities and verified owned lifetime remain
required before attempting a runtime custom asset.

### Portable multi-mesh project with actual NODE placement

DMSHPRJ1 now accepts distinct v2 or v3-over-v2 recipes for one
exact original native container, retaining the complete child
wire bytes and optional fields. It refuses two placement edits
to the same NODE and unsupported underlying mesh versions.
All original recipe preimages are independently replayed against
the original before any composed edit. Geometry is rewritten
first; sorted distinct raw NODE translations follow, preserving
all selected/unselected GPU packages and unrelated payloads.
Legacy pure geometry projects retain model-local preview mode.
A project containing a placement uses each mesh's actual
catalog-local native entity/NODE transform, including a sibling
with no explicit offset; it never mixes coordinate modes.

Two real authored meshes in 111405 now coexist with independent
native positions (-2,.25,0) and (2,.5,0). Exact cold re-read
confirmed the positions (float rounding), disjoint world bounds,
two complete materials and unchanged all headers/GPU suffix/DEP
relative to the pure mesh project. Only the two selected raw
NODE translation fields changed. Mixed placed/unplaced replay
retained the second at original (0,0,0). Full candidate SHA
b736545bae6f9299ca53b7a0028be9711163f9fed2065795b8120dd66165650d,
index c8ae7e894c56b8922bd9b3e4c6a3995e55dd938a72b64e87259835f4e7e50d68;
mixed candidate c2741c822c27389bd97a5aa6de672ff263403114dba25200717fee8c2298c562,
index 6ba9a3651097c0cbf5240627ebf4b81fd75a2cc8fcb20195fc2b50bcf454ad9b.

The same cold project rendered both models simultaneously on
RTX 4080: 9,563 and 12,286 isolated foreground pixels, zero
silhouette overlap, 21,849 combined pixels, 47,894 cross-angle
pixels, stable repeat and restored visible state, zero retained
CPU budget. Both real WPF themes and 280/540 widths passed
combine/save/reopen/preview and invalid/duplicate/cancel
preservation, including correct coordinate mode. Pure mesh
project UI and previous exact GPU hashes still pass. Full
default material/export suite passes, no build warnings.
Neither preview is a live in-game scene or installed mod.

### Bulk native identity coverage and DEP consumer census

The exact executable verifier now finds all matching direct E8
encodings to the known five DEP reader/copy/consumer functions
across executable sections. All six calls decode at exact unwind
boundaries: parser startup, entry insertion, record construction,
two dependency-list copy calls and one consuming lookup. No
matching E9, common RIP-relative LEA/MOV or 64-bit absolute
pointer encodings occur in the pinned binary. This strengthens
the observed typed-pair-only consumer finding; absence of these
encodings does not establish that no other code accesses the
dependency storage or uses computed/indirect references.

Word4 is not just the occurrence count of Word2 in the full
retail dependency table: of 741,652 Word2 values, 235,616 match
their observed count, 459,581 occur fewer times, and 46,455 occur
more times. These opaque words remain unqualified for allocation.

The native identity coverage checker bulk-opened every eligible
type-29 metadata container at or below 16 MiB and an additional
larger-only bounded cohort. The first cohort covered all 3,057
eligible rows (355,108 native entries); the second attempted
180 rows, parsed 168 (105,509 entries), and correctly reported
12 NativeMetadataLimit refusals. Across all 3,225 successfully
read containers, every native type/ID multiset exactly matched
its independent DEP inventory, zero extra directory/DEP pairs
or duplicates. Together this accounts for 98.77 percent of
the 3,265 indexed type-29 rows and 460,617 matched native
entries. The 12 refusals plus 28 rows outside the normal
128 MiB stored/256 MiB decoded bounds remain unqualified.
This is strong native namespace coverage, not a fresh
global ID allocation or runtime ownership certificate.

### Complete native directory inventory (prefix-only)

A distinct read-only audit now verifies fixed-pair DC_INFO prefixes
for all 3,265 indexed type-29 rows, including the 40 outside
the previous full-metadata profile. It validates the complete SEGS
v1 table (alignment, compressed/literal bounds, disjoint ranges,
declared totals and span), independently decodes only chunks
intersecting the directory and DC_DATA header with the existing
validated zlib reader, and handles the direct QZIP profile.
Every physical range is read through the revision-checking resolver
and hashed; total retained prefix is bounded to the declared
directory limit plus at most one chunk. The DC_DATA header and
logical extent must agree with the source profile. This does not
read the full object frames, suffix, or GPU payload.

Run:
`--native-identity-prefix-coverage <path-to-BigFile_PC.idx>`
against the pinned retail PC v18 index and DEP. Actual result:
3,265 selected, 3,265 directory prefixes parsed, zero refused,
3,265 exact native/DEP multisets, zero directory-only, zero DEP-only,
zero duplicate multisets; 460,657 directory pairs and DEP refs.
Thus fixed-pair directory inventory is complete for this exact
source. Full metadata-frame coverage remains 3,225/3,265;
opaque references, new ID allocation, resource lifetime, and live
registration remain unqualified. No game files were modified.